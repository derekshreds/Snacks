using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Admin;
using Snacks.MediaServer.Api.State;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.WatchImport;

/// <summary> A source account's assignment on the page: an existing profile, a new one, or (absent) skipped. </summary>
/// <param name="SourceUserId"> The source's id for the account. </param>
/// <param name="PlayerUserId"> An existing Snacks profile. </param>
/// <param name="Create"> A profile to create instead. </param>
public sealed record WatchImportAssignment(string SourceUserId, int? PlayerUserId, WatchImportNewProfile? Create);

/// <summary> A profile the import creates (the password is used once and never kept). </summary>
/// <param name="Username"> Username. </param>
/// <param name="DisplayName"> Display name. </param>
/// <param name="Password"> Password (an import needs one; a preview does not). </param>
/// <param name="Household"> A household profile: offered in the profile picker of every household device, as the Players page's switch. </param>
public sealed record WatchImportNewProfile(string Username, string? DisplayName, string? Password, bool Household = false);

/// <summary> What a run did for one source account. </summary>
/// <param name="SourceUserId"> The source account. </param>
/// <param name="SourceUserName"> Its name. </param>
/// <param name="PlayerUserId"> The profile (none: a preview of a profile to create). </param>
/// <param name="ProfileName"> The profile's name. </param>
/// <param name="Created"> Created by this import. </param>
/// <param name="Counts"> What it found and did (none: it failed). </param>
/// <param name="Unmatched"> Source titles that matched nothing (at most 200). </param>
/// <param name="Error"> Why it failed (no secret). </param>
public sealed record WatchRunUserResult(string SourceUserId, string SourceUserName, int? PlayerUserId, string ProfileName, bool Created, WatchPlanCounts? Counts,
                                        IReadOnlyList<string> Unmatched, string? Error);

/// <summary> The current or last run (<c>GET /api/media-server/watch-import/run</c>). </summary>
public sealed record WatchRunStatus
{
    /// <summary> <c>idle</c>, <c>running</c>, <c>done</c> or <c>failed</c>. </summary>
    public required string State { get; init; }

    /// <summary> <c>plex</c> / <c>jellyfin</c>. </summary>
    public string? Source { get; init; }

    /// <summary> <c>preview</c> (nothing written), <c>import</c> or <c>sync</c> (the schedule). </summary>
    public string? Kind { get; init; }

    /// <summary> UTC start. </summary>
    public DateTime? StartedAt { get; init; }

    /// <summary> UTC end. </summary>
    public DateTime? FinishedAt { get; init; }

    /// <summary> What it is doing now. </summary>
    public string? Step { get; init; }

    /// <summary> Per account. </summary>
    public IReadOnlyList<WatchRunUserResult> Users { get; init; } = [];

    /// <summary> Why the whole run failed (no secret). </summary>
    public string? Error { get; init; }
}

/// <summary> A source account on the page. </summary>
/// <param name="Id"> The source's id. </param>
/// <param name="Name"> Name. </param>
/// <param name="Email"> Email. </param>
/// <param name="Owner"> Owner / administrator. </param>
/// <param name="Importable"> Whether its history can be read. </param>
/// <param name="Note"> Why not. </param>
/// <param name="MappedTo"> The profile it was imported into before (this server). </param>
/// <param name="Suggestion"> A profile with the same name (a hint: the page never maps by itself). </param>
/// <param name="SuggestedUsername"> A username for a new profile. </param>
public sealed record WatchImportUserView(string Id, string Name, string? Email, bool Owner, bool Importable, string? Note, int? MappedTo, int? Suggestion, string SuggestedUsername);

/// <summary> A Snacks profile on the page. </summary>
/// <param name="Id"> Profile id. </param>
/// <param name="Name"> Display name (or username). </param>
/// <param name="Username"> Username. </param>
public sealed record WatchImportProfileView(int Id, string Name, string Username);

/// <summary>
///     Imports watch history from Plex and Jellyfin into Snacks profiles: on the page (preview, import — creating a profile for an
///     account the administrator chose to create, with the password typed for it) and, opt-in, on a schedule for the accounts mapped
///     before (<see cref="WatchSyncService"/>). Additive (<see cref="WatchImportPlanner"/>): titles watched there become watched here,
///     resume positions come over where Snacks has none, nothing is ever un-marked, and an un-watch in Snacks is respected. Each
///     profile is written under its state lock with its rows read then (<see cref="UserStateService.UnderProfileLockAsync{T}"/>); titles
///     the profile may not see are left alone. One run at a time; mappings belong to one server (another server: none apply).
///     Passwords and source tokens never reach a run's status, a log or <c>watch-import.json</c>.
/// </summary>
public sealed partial class WatchImportService
{
    private readonly IReadOnlyDictionary<WatchSourceKind, IWatchSource> _sources;
    private readonly IDbContextFactory<MediaServerDbContext> _contexts;
    private readonly UserStateService _states;
    private readonly PlayerAdminService _players;
    private readonly WatchImportStore _store;
    private readonly MediaServerFeature _feature;
    private readonly TimeProvider _clock;
    private readonly ILogger<WatchImportService>? _logger;
    private readonly SemaphoreSlim _run = new(1, 1);
    private readonly object _gate = new();
    private WatchRunStatus _status = new() { State = "idle" };
    private Task _current = Task.CompletedTask;

    /// <summary> Creates the service (DI). </summary>
    /// <param name="sources"> The sources (the first of each kind is used). </param>
    /// <param name="contexts"> mediaserver.db. </param>
    /// <param name="states"> Profile state writes. </param>
    /// <param name="players"> Profile creation. </param>
    /// <param name="store"> Mappings and schedules. </param>
    /// <param name="feature"> The media server switch. </param>
    /// <param name="clock"> Time source. </param>
    /// <param name="logger"> Logger. </param>
    public WatchImportService(IEnumerable<IWatchSource> sources, IDbContextFactory<MediaServerDbContext> contexts, UserStateService states, PlayerAdminService players,
                              WatchImportStore store, MediaServerFeature feature, TimeProvider clock, ILogger<WatchImportService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _sources  = sources.GroupBy(s => s.Kind).ToDictionary(g => g.Key, g => g.First());
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _states   = states ?? throw new ArgumentNullException(nameof(states));
        _players  = players ?? throw new ArgumentNullException(nameof(players));
        _store    = store ?? throw new ArgumentNullException(nameof(store));
        _feature  = feature ?? throw new ArgumentNullException(nameof(feature));
        _clock    = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger   = logger;
    }

    /// <summary> The source of <paramref name="kind"/>, if registered. </summary>
    /// <param name="kind"> A source. </param>
    public IWatchSource? Source(WatchSourceKind kind) => _sources.GetValueOrDefault(kind);

    /// <summary> The current or last run. </summary>
    public WatchRunStatus Status
    {
        get { lock (_gate) return _status; }
    }

    /// <summary> Whether a run is going on. </summary>
    public bool Busy => Status.State == "running";

    /// <summary> The task of the current or last run (tests wait on it). </summary>
    internal Task Current
    {
        get { lock (_gate) return _current; }
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    /******************************************************************
     *  Accounts
     ******************************************************************/

    /// <summary> The source's accounts, the profiles they were mapped to (this server), name hints, and the Snacks profiles. </summary>
    /// <param name="kind"> The source. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    /// <exception cref="WatchSourceException"> The source is not set up or cannot be read. </exception>
    public async Task<(string ServerId, IReadOnlyList<WatchImportUserView> Users, IReadOnlyList<WatchImportProfileView> Profiles)> UsersAsync(WatchSourceKind kind,
        CancellationToken cancellationToken)
    {
        var source = Configured(kind);
        var server = await source.ServerIdAsync(cancellationToken).ConfigureAwait(false);
        var users  = await source.UsersAsync(cancellationToken).ConfigureAwait(false);
        var config = _store.Get(kind);
        var profiles = await ProfilesAsync(cancellationToken).ConfigureAwait(false);
        var ids = profiles.Select(p => p.Id).ToHashSet();
        var mapped = config.ServerId == server
            ? config.Mappings.Where(m => ids.Contains(m.PlayerUserId)).GroupBy(m => m.SourceUserId).ToDictionary(g => g.Key, g => g.Last().PlayerUserId)
            : [];
        var views = users.Select(u => new WatchImportUserView(u.Id, u.Name, u.Email, u.Owner, u.Importable, u.Note,
                                                              mapped.TryGetValue(u.Id, out var to) ? to : null, Suggest(u, profiles), UsernameFor(u))).ToList();
        return (server, views, profiles);
    }

    private async Task<List<WatchImportProfileView>> ProfilesAsync(CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return (await db.PlayerUsers.AsNoTracking().OrderBy(u => u.DisplayName).ThenBy(u => u.Username)
                         .Select(u => new { u.Id, u.DisplayName, u.Username }).ToListAsync(cancellationToken).ConfigureAwait(false))
               .Select(u => new WatchImportProfileView(u.Id, string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName, u.Username)).ToList();
    }

    /// <summary> A profile whose username or name is the account's name, or its email's local part (a hint, never applied by itself). </summary>
    private static int? Suggest(WatchSourceUser user, IReadOnlyList<WatchImportProfileView> profiles)
    {
        var keys = new[] { user.Name, user.Email?.Split('@')[0] }.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => Key(k!)).ToHashSet();
        var hits = profiles.Where(p => keys.Contains(Key(p.Username)) || keys.Contains(Key(p.Name))).ToList();
        return hits.Count == 1 ? hits[0].Id : null;
    }

    private static string Key(string name) => NonWord().Replace(name.Trim().ToLowerInvariant(), "");

    /// <summary> A valid Snacks username made from the account's name (3–64 of a–z, 0–9, <c>.</c>, <c>_</c>, <c>-</c>). </summary>
    internal static string UsernameFor(WatchSourceUser user)
    {
        var name = Invalid().Replace((user.Name ?? "").Trim().ToLowerInvariant().Replace(' ', '.'), "");
        name = name.TrimStart('.', '_', '-');
        if (name.Length < 3) name = (name + "viewer").TrimStart('.', '_', '-');
        return name.Length > 64 ? name[..64] : name;
    }

    [GeneratedRegex("[^a-z0-9]", RegexOptions.CultureInvariant)]
    private static partial Regex NonWord();

    [GeneratedRegex("[^a-z0-9._-]", RegexOptions.CultureInvariant)]
    private static partial Regex Invalid();

    /******************************************************************
     *  Runs
     ******************************************************************/

    /// <summary>
    ///     Starts a preview (<paramref name="write"/> false: nothing is written or created) or an import of <paramref name="assignments"/>.
    ///     An import first creates the profiles to create (the password typed for each, used once) and saves the mappings; the run then
    ///     goes on in the background (<see cref="Status"/>). Answers why it cannot start.
    /// </summary>
    /// <param name="kind"> The source. </param>
    /// <param name="assignments"> The accounts to import and where (accounts not listed are skipped). </param>
    /// <param name="write"> Import (true) or preview. </param>
    /// <param name="cancellationToken"> Cancellation (of the start; the run itself stops with the media server). </param>
    public async Task<PlayerOutcome<WatchRunStatus>> StartAsync(WatchSourceKind kind, IReadOnlyList<WatchImportAssignment> assignments, bool write,
                                                                CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(assignments);
        if (!_feature.IsEnabled) return PlayerFailure.BadRequest("The media server is off.");
        if (assignments.Count == 0) return PlayerFailure.BadRequest("Choose at least one account to import.");
        if (!_run.Wait(0)) return Conflict();
        var started = false;
        try
        {
            IWatchSource source;
            string server;
            IReadOnlyList<WatchSourceUser> users;
            try
            {
                source = Configured(kind);
                server = await source.ServerIdAsync(cancellationToken).ConfigureAwait(false);
                users  = await source.UsersAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (WatchSourceException ex)
            {
                return PlayerFailure.BadRequest(ex.Message);
            }

            var problems = await ValidateAsync(assignments, users, write, cancellationToken).ConfigureAwait(false);
            if (problems.Count > 0) return PlayerFailure.BadRequest(string.Join(" ", problems));

            var targets = new List<Target>();
            foreach (var assignment in assignments)
            {
                var user = users.First(u => u.Id == assignment.SourceUserId);
                if (assignment.Create is { } create && write)
                {
                    var created = await CreateProfileAsync(create, cancellationToken).ConfigureAwait(false);
                    if (!created.Succeeded)
                        return PlayerFailure.BadRequest($"\"{create.Username}\" could not be created: {created.Failure!.Message}" +
                                                        (targets.Any(t => t.Created) ? " The profiles created before it were kept." : ""));
                    targets.Add(new Target(user, created.Value!.Player.Id, created.Value.Player.DisplayName, Created: true));
                }
                else if (assignment.Create is { } preview) targets.Add(new Target(user, null, preview.DisplayName ?? preview.Username, Created: false));
                else targets.Add(new Target(user, assignment.PlayerUserId!.Value, await ProfileNameAsync(assignment.PlayerUserId.Value, cancellationToken).ConfigureAwait(false), Created: false));
            }
            if (write) SaveMappings(kind, server, targets);

            var runKind = write ? "import" : "preview";
            lock (_gate)
            {
                _status = new WatchRunStatus { State = "running", Source = WatchSources.Wire(kind), Kind = runKind, StartedAt = Now, Step = "Starting" };
                _current = Task.Run(() => RunAsync(source, kind, server, targets, runKind, write, CancellationToken.None));
            }
            started = true;
            return Status;
        }
        finally
        {
            if (!started) _run.Release();
        }
    }

    /// <summary>
    ///     The schedule's sync of <paramref name="kind"/>: its mapped accounts, into their profiles, when it is on and they belong to the
    ///     server the integration names now. Nothing when another run is going on (the next tick tries again) or nothing is mapped.
    ///     Never creates a profile. Returns whether it ran.
    /// </summary>
    /// <param name="kind"> The source. </param>
    /// <param name="cancellationToken"> Stops it. </param>
    public async Task<bool> SyncAsync(WatchSourceKind kind, CancellationToken cancellationToken)
    {
        var config = _store.Get(kind);
        if (!config.ScheduleEnabled || config.Mappings.Count == 0 || _sources.GetValueOrDefault(kind) is not { Configured: true } source) return false;
        if (!_run.Wait(0)) return false;
        var started = false;
        try
        {
            string server;
            IReadOnlyList<WatchSourceUser> users;
            try
            {
                server = await source.ServerIdAsync(cancellationToken).ConfigureAwait(false);
                users  = await source.UsersAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (WatchSourceException ex)
            {
                RecordRun(kind, "sync", ok: false, ex.Message, []);
                return true;
            }
            if (config.ServerId != server)
            {
                RecordRun(kind, "sync", ok: false, $"{WatchSources.Name(kind)} now names another server; import from the page again to map its accounts.", []);
                return true;
            }
            var profiles = (await ProfilesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(p => p.Id);
            var targets = config.Mappings
                .Where(m => profiles.ContainsKey(m.PlayerUserId) && users.Any(u => u.Id == m.SourceUserId && u.Importable))
                .Select(m => new Target(users.First(u => u.Id == m.SourceUserId), m.PlayerUserId, profiles[m.PlayerUserId].Name, Created: false)).ToList();
            if (targets.Count == 0)
            {
                // Recorded, so the next attempt waits for the interval (no source is asked every minute for nothing).
                RecordRun(kind, "sync", ok: false, "None of the mapped accounts can be imported now (removed, no longer shared, or their profiles deleted).", []);
                return true;
            }
            lock (_gate)
            {
                _status = new WatchRunStatus { State = "running", Source = WatchSources.Wire(kind), Kind = "sync", StartedAt = Now, Step = "Starting" };
                _current = Task.Run(() => RunAsync(source, kind, server, targets, "sync", write: true, cancellationToken), CancellationToken.None);
            }
            started = true;
            await Current.ConfigureAwait(false);
            return true;
        }
        finally
        {
            if (!started) _run.Release();
        }
    }

    private sealed record Target(WatchSourceUser User, int? PlayerUserId, string ProfileName, bool Created);

    private async Task RunAsync(IWatchSource source, WatchSourceKind kind, string server, IReadOnlyList<Target> targets, string runKind, bool write,
                                CancellationToken cancellationToken)
    {
        var results = new List<WatchRunUserResult>();
        string? failure = null;
        try
        {
            WatchTitleMatcher? matcher = null;
            foreach (var target in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The database is only opened while the media server is on: a run stops when it is turned off.
                if (!_feature.IsEnabled) throw new OperationCanceledException();
                Step($"Reading {target.User.Name}'s history from {WatchSources.Name(kind)}", results);
                try
                {
                    var history = await source.HistoryAsync(target.User.Id, cancellationToken).ConfigureAwait(false);
                    if (history.ServerId != server) throw new WatchSourceException($"{WatchSources.Name(kind)} changed server during the import.");
                    if (matcher == null)
                    {
                        Step("Matching titles with the Snacks library", results);
                        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                        matcher = await WatchTitleMatcher.BuildAsync(db, history.Roots, cancellationToken).ConfigureAwait(false);
                    }
                    Step($"{(write ? "Importing" : "Previewing")} {target.User.Name} → {target.ProfileName}", results);
                    var plan = await PlanAsync(kind, matcher, history, target, write, cancellationToken).ConfigureAwait(false);
                    results.Add(new WatchRunUserResult(target.User.Id, target.User.Name, target.PlayerUserId, target.ProfileName, target.Created, plan.Counts, plan.Unmatched, null));
                }
                catch (WatchSourceException ex)
                {
                    results.Add(new WatchRunUserResult(target.User.Id, target.User.Name, target.PlayerUserId, target.ProfileName, target.Created, null, [], ex.Message));
                }
                catch (Exception ex) when (ex is DbUpdateException or Microsoft.Data.Sqlite.SqliteException)
                {
                    // This account's write failed (a title merged away meanwhile, a busy database): its transaction rolled back;
                    // the other accounts go on.
                    _logger?.LogWarning(ex, "Watch import: writing {Source} account history failed", WatchSources.Wire(kind));
                    results.Add(new WatchRunUserResult(target.User.Id, target.User.Name, target.PlayerUserId, target.ProfileName, target.Created, null, [],
                                                       "Its titles could not be written to the Snacks database; nothing was changed for it. Try again."));
                }
            }
        }
        catch (OperationCanceledException)
        {
            failure = "Stopped (the media server was turned off).";
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            failure = "The import failed while reading or writing the Snacks database.";
            _logger?.LogWarning(ex, "Watch import: {Source} run failed", WatchSources.Wire(kind));
        }
        finally
        {
            var ok = failure == null && results.All(r => r.Error == null);
            lock (_gate)
            {
                _status = _status with
                {
                    State = failure == null ? "done" : "failed", FinishedAt = Now, Step = null, Users = results.ToList(), Error = failure,
                };
            }
            if (runKind != "preview") RecordRun(kind, runKind, ok, failure ?? results.FirstOrDefault(r => r.Error != null)?.Error, results);
            _logger?.LogInformation("Watch import: {Kind} from {Source} finished for {Users} account(s): {Newly} watched, {Resumed} resume positions, {Unmatched} unmatched",
                                    runKind, WatchSources.Wire(kind), results.Count, results.Sum(r => r.Counts?.NewlyWatched ?? 0),
                                    results.Sum(r => r.Counts?.ResumeImported ?? 0), results.Sum(r => r.Counts?.Unmatched ?? 0));
            _run.Release();
        }
    }

    /// <summary> Matches, filters through the profile's policy and plans (a preview reads the rows; an import writes under the lock). </summary>
    private async Task<WatchPlan> PlanAsync(WatchSourceKind kind, WatchTitleMatcher matcher, SourceHistory history, Target target, bool write,
                                            CancellationToken cancellationToken)
    {
        var matched = history.Titles.Select(matcher.Match).ToList();
        var ids = matched.SelectMany(m => m.ItemIds).Distinct().ToList();
        var items = ids.Select(matcher.Item).OfType<PlanItem>().ToDictionary(i => i.Id);
        var ancestors = items.Values.SelectMany(i => new[] { i.SeasonId, i.ShowId }).OfType<int>().Distinct().ToList();

        HashSet<int> visible;
        await using (var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var policy = target.PlayerUserId is { } userId ? await PolicyAsync(db, userId, cancellationToken).ConfigureAwait(false) : PlayerViewerPolicy.Unrestricted;
            visible = policy == null ? [] : await PlayerPolicy.VisibleIdsAsync(db, policy, ids, cancellationToken).ConfigureAwait(false);
            if (!write || target.PlayerUserId is not { } profile)
            {
                // A preview: the profile's rows as they are now (a profile still to be created has none).
                var rows = new Dictionary<int, PlanRow>();
                var marks = new Dictionary<int, DateTime>();
                var shows = new HashSet<int>();
                if (target.PlayerUserId is { } existing)
                {
                    foreach (var chunk in ids.Chunk(500))
                        foreach (var row in await db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == existing && chunk.Contains(s.CatalogItemId))
                                                    .ToListAsync(cancellationToken).ConfigureAwait(false))
                            rows[row.CatalogItemId] = Snapshot(row);
                    marks = await MarksAsync(db, existing, ids, cancellationToken).ConfigureAwait(false);
                    shows = await ShowsInProgressAsync(db, existing, cancellationToken).ConfigureAwait(false);
                }
                return WatchImportPlanner.Plan(new PlanInput { Titles = matched, Items = items, Visible = visible, Rows = rows, Marks = marks, ShowsInProgress = shows, Now = Now });
            }
        }

        // An import: the rows and marks read under the profile's lock, the plan made and applied there, in one transaction.
        var source = WatchSources.Wire(kind);
        return await _states.UnderProfileLockAsync(target.PlayerUserId!.Value, async (db, rows, now) =>
        {
            var profile = target.PlayerUserId!.Value;
            await rows.LoadAsync(ids.Concat(ancestors), cancellationToken).ConfigureAwait(false);
            var snapshot = ids.Select(id => (id, row: rows.Find(id))).Where(r => r.row != null).ToDictionary(r => r.id, r => Snapshot(r.row!));
            var marks = await MarksAsync(db, profile, ids, cancellationToken).ConfigureAwait(false);
            var shows = await ShowsInProgressAsync(db, profile, cancellationToken).ConfigureAwait(false);
            var plan = WatchImportPlanner.Plan(new PlanInput { Titles = matched, Items = items, Visible = visible, Rows = snapshot, Marks = marks, ShowsInProgress = shows, Now = now });
            WatchImportPlanner.Apply(plan, rows.Ensure, now);
            var marked = plan.Marked.ToHashSet();
            if (marked.Count > 0)
            {
                var existing = (await db.WatchImportMarks.Where(m => m.PlayerUserId == profile && marked.Contains(m.CatalogItemId))
                                        .ToListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(m => m.CatalogItemId);
                foreach (var id in marked)
                {
                    if (existing.TryGetValue(id, out var mark))
                    {
                        mark.MarkedAt = now;
                        mark.Source   = source;
                    }
                    else db.WatchImportMarks.Add(new WatchImportMark { PlayerUserId = profile, CatalogItemId = id, Source = source, MarkedAt = now });
                }
            }
            return plan;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static PlanRow Snapshot(UserItemState row) => new(row.Completed, row.PositionSeconds, row.PlayCount, row.LastPlayedAt, row.UpdatedAt);

    private static async Task<Dictionary<int, DateTime>> MarksAsync(MediaServerDbContext db, int userId, IReadOnlyCollection<int> ids, CancellationToken cancellationToken)
    {
        var marks = new Dictionary<int, DateTime>();
        foreach (var chunk in ids.Chunk(500))
            foreach (var mark in await db.WatchImportMarks.AsNoTracking().Where(m => m.PlayerUserId == userId && chunk.Contains(m.CatalogItemId))
                                         .Select(m => new { m.CatalogItemId, m.MarkedAt }).ToListAsync(cancellationToken).ConfigureAwait(false))
                marks[mark.CatalogItemId] = mark.MarkedAt;
        return marks;
    }

    /// <summary> Shows with an episode in progress for the profile in Snacks (a resume position, not watched). </summary>
    private static async Task<HashSet<int>> ShowsInProgressAsync(MediaServerDbContext db, int userId, CancellationToken cancellationToken)
        => (await (from s in db.UserItemStates.AsNoTracking()
                   where s.PlayerUserId == userId && s.PositionSeconds > 0 && !s.Completed
                   join e in db.CatalogItems.AsNoTracking() on s.CatalogItemId equals e.Id
                   where e.Type == CatalogItemType.Episode && e.GrandparentId != null
                   select e.GrandparentId!.Value).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();

    private static async Task<PlayerViewerPolicy?> PolicyAsync(MediaServerDbContext db, int userId, CancellationToken cancellationToken)
    {
        var user = await db.PlayerUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken).ConfigureAwait(false);
        if (user == null) return null;
        var libraries = await db.PlayerUserLibraries.AsNoTracking().Where(l => l.PlayerUserId == userId).Select(l => l.LibraryId).ToListAsync(cancellationToken).ConfigureAwait(false);
        return PlayerViewerPolicy.For(user, libraries);
    }

    /******************************************************************
     *  Checks, profiles, mappings
     ******************************************************************/

    private IWatchSource Configured(WatchSourceKind kind)
        => _sources.GetValueOrDefault(kind) is { Configured: true } source
            ? source
            : throw new WatchSourceException($"{WatchSources.Name(kind)} is not set up: turn it on and enter its URL and {(kind == WatchSourceKind.Plex ? "token" : "API key")} under Settings → Connections.");

    private async Task<List<string>> ValidateAsync(IReadOnlyList<WatchImportAssignment> assignments, IReadOnlyList<WatchSourceUser> users, bool write,
                                                   CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var profiles = await db.PlayerUsers.AsNoTracking().Select(u => new { u.Id, u.Username }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var newNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assignment in assignments)
        {
            var user = users.FirstOrDefault(u => u.Id == assignment.SourceUserId);
            if (user == null) { problems.Add("An account is no longer on the server; reload the list."); continue; }
            if (!user.Importable) { problems.Add($"{user.Name}: {user.Note ?? "its history cannot be read."}"); continue; }
            if (assignments.Count(a => a.SourceUserId == assignment.SourceUserId) > 1) { problems.Add($"{user.Name} is listed twice."); continue; }
            if (assignment.Create is { } create)
            {
                var username = PlayerCredentialRules.NormalizeUsername(create.Username);
                if (!PlayerCredentialRules.IsValidUsername(username))
                    problems.Add($"{user.Name}: the username must be 3–64 characters of letters, digits, \".\", \"_\" or \"-\", starting with a letter or digit.");
                else if (profiles.Any(p => string.Equals(p.Username, username, StringComparison.OrdinalIgnoreCase)) || !newNames.Add(username))
                    problems.Add($"{user.Name}: the username \"{username}\" is taken.");
                if (write && !PlayerCredentialRules.IsValidPassword(create.Password))
                    problems.Add($"{user.Name}: the password must be {PlayerCredentialRules.PasswordMinLength}–{PlayerCredentialRules.PasswordMaxLength} characters.");
            }
            else if (assignment.PlayerUserId is not { } id || profiles.All(p => p.Id != id))
                problems.Add($"{user.Name}: choose a profile, or create one.");
        }
        return problems;
    }

    private async Task<PlayerOutcome<PlayerAdminDetail>> CreateProfileAsync(WatchImportNewProfile create, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.SerializeToElement(new
        {
            username    = PlayerCredentialRules.NormalizeUsername(create.Username),
            password    = create.Password,
            displayName = string.IsNullOrWhiteSpace(create.DisplayName) ? create.Username.Trim() : create.DisplayName.Trim(),
            avatarColor = await UnusedAvatarColorAsync(cancellationToken).ConfigureAwait(false),
            isHouseholdProfile = create.Household,
        });
        return await _players.CreateAsync(body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary> The first palette color no profile shows (its own color, or the automatic one of its username); else the least used. </summary>
    private async Task<string> UnusedAvatarColorAsync(CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var shown = (await db.PlayerUsers.AsNoTracking().Select(u => new { u.AvatarColor, u.Username }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .Select(u => (string.IsNullOrEmpty(u.AvatarColor) ? PlayerCredentialRules.DefaultAvatarColor(u.Username) : u.AvatarColor).ToLowerInvariant())
            .ToList();
        return PlayerCredentialRules.AvatarPalette.OrderBy(color => shown.Count(c => c == color)).First();
    }

    private async Task<string> ProfileNameAsync(int id, CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var user = await db.PlayerUsers.AsNoTracking().Where(u => u.Id == id).Select(u => new { u.DisplayName, u.Username }).FirstAsync(cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName;
    }

    private void SaveMappings(WatchSourceKind kind, string server, IReadOnlyList<Target> targets)
        => _store.Update(kind, config =>
        {
            if (config.ServerId != server)
            {
                config.Mappings.Clear();
                config.ServerId = server;
            }
            foreach (var target in targets)
            {
                if (target.PlayerUserId is not { } profile) continue;
                config.Mappings.RemoveAll(m => m.SourceUserId == target.User.Id);
                config.Mappings.Add(new WatchUserMapping { SourceUserId = target.User.Id, SourceUserName = target.User.Name, PlayerUserId = profile });
            }
        });

    private void RecordRun(WatchSourceKind kind, string runKind, bool ok, string? error, IReadOnlyList<WatchRunUserResult> results)
    {
        try
        {
            _store.Update(kind, config => config.LastRun = new WatchRunSummary
            {
                At = Now, Kind = runKind, Succeeded = ok, Error = error, Users = results.Count(r => r.Error == null),
                NewlyWatched = results.Sum(r => r.Counts?.NewlyWatched ?? 0), ResumeImported = results.Sum(r => r.Counts?.ResumeImported ?? 0),
                Unmatched = results.Sum(r => r.Counts?.Unmatched ?? 0),
            });
        }
        catch (IOException ex)
        {
            _logger?.LogWarning(ex, "Watch import: the last run of {Source} could not be saved", WatchSources.Wire(kind));
        }
    }

    private void Step(string step, IReadOnlyList<WatchRunUserResult> results)
    {
        lock (_gate) _status = _status with { Step = step, Users = results.ToList() };
    }

    private static PlayerFailure Conflict() => new(StatusCodes.Status409Conflict, "busy", "An import is already running; wait for it to finish.");
}
