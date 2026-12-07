using Snacks.MediaServer.Api.State;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.WatchImport;

/// <summary> A catalog movie or episode as the planner needs it. </summary>
/// <param name="Id"> Catalog item id. </param>
/// <param name="Type"> Movie or episode. </param>
/// <param name="SeasonId"> An episode's season. </param>
/// <param name="ShowId"> An episode's show. </param>
/// <param name="DurationSeconds"> Runtime. </param>
public sealed record PlanItem(int Id, CatalogItemType Type, int? SeasonId, int? ShowId, double? DurationSeconds);

/// <summary> A profile's state row as the planner reads it. </summary>
/// <param name="Completed"> Watched. </param>
/// <param name="PositionSeconds"> Resume position. </param>
/// <param name="PlayCount"> Plays counted. </param>
/// <param name="LastPlayedAt"> Last play (UTC). </param>
/// <param name="UpdatedAt"> Last change (UTC): an un-watch's time. </param>
public sealed record PlanRow(bool Completed, double PositionSeconds, int PlayCount, DateTime? LastPlayedAt, DateTime UpdatedAt)
{
    /// <summary> Whether the row carries any watch state (a My List entry alone does not). </summary>
    public bool HasWatchState => Completed || PositionSeconds > 0 || PlayCount > 0 || LastPlayedAt != null;
}

/// <summary> One change to a profile's row: every value only ever moves forward when applied. </summary>
public sealed record PlanChange
{
    /// <summary> The movie or episode. </summary>
    public required int ItemId { get; init; }

    /// <summary> Mark watched (the resume position goes, as a completion's does). </summary>
    public bool Complete { get; init; }

    /// <summary> A resume position to set (on a row with no watch state). </summary>
    public double? Position { get; init; }

    /// <summary> Plays: raised to this when higher. </summary>
    public int? PlayCount { get; init; }

    /// <summary> Last play: moved to this when later. </summary>
    public DateTime? LastPlayedAt { get; init; }

    /// <summary> The version a resume position is for (matched by file). </summary>
    public int? LastFileId { get; init; }

    /// <summary> Record that the import marked it watched (<see cref="WatchImportMark"/>). </summary>
    public bool Mark { get; init; }
}

/// <summary> What a plan does and found, for one source user and profile. </summary>
public sealed record WatchPlanCounts
{
    /// <summary> Titles watched on the source. </summary>
    public int Watched { get; init; }

    /// <summary> Titles in progress on the source. </summary>
    public int InProgress { get; init; }

    /// <summary> Source titles that matched nothing in Snacks. </summary>
    public int Unmatched { get; init; }

    /// <summary> Matched titles the profile may not see (parental controls, library access): left alone. </summary>
    public int NotVisible { get; init; }

    /// <summary> Titles marked watched now. </summary>
    public int NewlyWatched { get; init; }

    /// <summary> Titles already watched in Snacks (play count and last play only move forward). </summary>
    public int AlreadyWatched { get; init; }

    /// <summary> Titles the import marked before that the profile has since un-watched in Snacks: left un-watched. </summary>
    public int KeptUnwatched { get; init; }

    /// <summary> Titles in progress in Snacks more recently than they were watched on the source: left in progress. </summary>
    public int KeptInProgress { get; init; }

    /// <summary> Resume positions brought over. </summary>
    public int ResumeImported { get; init; }

    /// <summary> Resume positions left out: the title or its show already has watch state in Snacks, or it is at the end. </summary>
    public int ResumeSkipped { get; init; }
}

/// <summary> A plan: the row changes, the ancestor stamps and the counts. </summary>
/// <param name="Changes"> Changes to movies and episodes. </param>
/// <param name="Stamps"> Seasons and shows whose last play moves to at least this (Continue watching's order). </param>
/// <param name="Counts"> What it does and found. </param>
/// <param name="Unmatched"> Source titles that matched nothing (at most <see cref="WatchImportPlanner.UnmatchedListed"/>). </param>
/// <param name="MarkOnly">
///     Titles watched on the source and already watched in Snacks, with no import mark yet: they get one (their rows are not
///     touched), so an un-watch in Snacks later is respected for them too.
/// </param>
public sealed record WatchPlan(IReadOnlyList<PlanChange> Changes, IReadOnlyDictionary<int, DateTime> Stamps, WatchPlanCounts Counts, IReadOnlyList<string> Unmatched,
                               IReadOnlyList<int> MarkOnly)
{
    /// <summary> Every title this plan records an import mark for (marked watched now, or found already watched). </summary>
    public IEnumerable<int> Marked => Changes.Where(c => c.Mark).Select(c => c.ItemId).Concat(MarkOnly).Distinct();
}

/// <summary> Everything a plan reads (the profile's rows and marks are read at write time, under the profile's lock). </summary>
public sealed record PlanInput
{
    /// <summary> The source titles and what they matched. </summary>
    public required IReadOnlyList<MatchedTitle> Titles { get; init; }

    /// <summary> The matched catalog items. </summary>
    public required IReadOnlyDictionary<int, PlanItem> Items { get; init; }

    /// <summary> The matched items the profile may see. </summary>
    public required IReadOnlySet<int> Visible { get; init; }

    /// <summary> The profile's rows of the matched items. </summary>
    public required IReadOnlyDictionary<int, PlanRow> Rows { get; init; }

    /// <summary> Items an import marked watched for the profile before → when. </summary>
    public required IReadOnlyDictionary<int, DateTime> Marks { get; init; }

    /// <summary> Shows with an episode in progress in Snacks for the profile. </summary>
    public required IReadOnlySet<int> ShowsInProgress { get; init; }

    /// <summary> UTC now. </summary>
    public required DateTime Now { get; init; }
}

/// <summary>
///     Decides what an import of one source user's history does to one Snacks profile. Additive: nothing watched in Snacks is
///     ever un-marked, play counts and last plays only move forward, and a resume position never replaces one Snacks has.
///     <list type="bullet">
///         <item><b>Watched on the source</b> → watched in Snacks, with the source's play count and date — except a title the
///               import marked before and the profile un-watched in Snacks since (left un-watched unless the source shows a watch
///               after that), and a title in progress in Snacks more recently than it was watched there (left in progress, its
///               play counted: a re-watch).</item>
///         <item><b>In progress on the source</b> → its resume position, only on a movie or episode with no watch state in Snacks,
///               only when the show has no episode in progress in Snacks, one episode per show (the latest), never one at the end.</item>
///         <item>Titles the profile may not see (parental controls, library access) are left alone; seasons and shows carry
///               the latest play below them, as a play in Snacks stamps them.</item>
///     </list>
///     Pure: unit-tested.
/// </summary>
public static class WatchImportPlanner
{
    /// <summary> Unmatched titles a plan lists by name at most. </summary>
    public const int UnmatchedListed = 200;

    private static readonly DateTime Earliest = new(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary> Plans the import of <paramref name="input"/>. </summary>
    /// <param name="input"> Titles, items, visibility, the profile's rows and marks. </param>
    public static WatchPlan Plan(PlanInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var now = input.Now;
        int watched = 0, inProgress = 0, unmatched = 0, notVisible = 0, newly = 0, already = 0, keptUnwatched = 0, keptInProgress = 0, resumed = 0, resumeSkipped = 0;
        var unmatchedNames = new List<string>();
        var changes = new Dictionary<int, PlanChange>();

        // ---- watched: one decision per item, from every source title that matched it (the latest date, the most plays) ----
        var watchedItems = new Dictionary<int, (DateTime? At, int Plays, int? FileId)>();
        foreach (var title in input.Titles.Where(t => t.Title.Watched))
        {
            watched++;
            if (title.ItemIds.Count == 0)
            {
                unmatched++;
                if (unmatchedNames.Count < UnmatchedListed) unmatchedNames.Add(title.Title.Display);
                continue;
            }
            var shown = title.ItemIds.Where(input.Visible.Contains).ToList();
            if (shown.Count == 0)
            {
                notVisible++;
                continue;
            }
            var at = Clamp(title.Title.LastPlayedAt, now);
            foreach (var id in shown)
            {
                var plays = Math.Max(1, title.Title.PlayCount);
                watchedItems[id] = watchedItems.TryGetValue(id, out var seen)
                    ? (Later(seen.At, at), Math.Max(seen.Plays, plays), seen.FileId ?? title.FileId)
                    : (at, plays, title.FileId);
            }
        }
        var markOnly = new List<int>();
        foreach (var (id, source) in watchedItems)
        {
            var row = input.Rows.GetValueOrDefault(id);
            if (row is { Completed: true })
            {
                // Already watched here: values only move forward, and the title is marked (once) so that an un-watch in Snacks
                // later is respected for it as for one the import marked watched itself.
                already++;
                var unmarked = !input.Marks.ContainsKey(id);
                if (source.Plays > row.PlayCount || IsLater(source.At, row.LastPlayedAt))
                    changes[id] = new PlanChange { ItemId = id, PlayCount = source.Plays, LastPlayedAt = source.At, Mark = unmarked };
                else if (unmarked) markOnly.Add(id);
                continue;
            }
            if (input.Marks.TryGetValue(id, out var markedAt))
            {
                // Marked by an import, not watched now: the profile un-watched it in Snacks. A watch on the source after that
                // (after the row last changed) marks it again; anything older leaves it as the profile left it.
                if (source.At is { } at && at > (row?.UpdatedAt ?? markedAt)) changes[id] = Completion(id, row, source);
                else { keptUnwatched++; continue; }
                newly++;
                continue;
            }
            if (row is { PositionSeconds: > 0 } && !IsLater(source.At, row.LastPlayedAt))
            {
                // In progress in Snacks since (a re-watch): it stays in progress; its play is counted.
                keptInProgress++;
                if (row.PlayCount == 0) changes[id] = new PlanChange { ItemId = id, PlayCount = source.Plays };
                continue;
            }
            changes[id] = Completion(id, row, source);
            newly++;
        }

        // ---- in progress: the latest per show, only where Snacks has no watch state on it or on its show ----
        var resumeTitles = new List<(MatchedTitle Title, int ItemId)>();
        foreach (var title in input.Titles.Where(t => !t.Title.Watched && t.Title.PositionSeconds > 0))
        {
            inProgress++;
            if (title.ItemIds.Count == 0)
            {
                unmatched++;
                if (unmatchedNames.Count < UnmatchedListed) unmatchedNames.Add(title.Title.Display + " (in progress)");
                continue;
            }
            var id = title.ItemIds.FirstOrDefault(input.Visible.Contains);
            if (id == 0)
            {
                notVisible++;
                continue;
            }
            resumeTitles.Add((title, id));
        }
        var picked = resumeTitles
            .GroupBy(r => input.Items.TryGetValue(r.ItemId, out var item) && item.Type == CatalogItemType.Episode && item.ShowId is { } show ? -show : r.ItemId)
            .Select(g => g.OrderByDescending(r => r.Title.Title.LastPlayedAt ?? DateTime.MinValue).ThenByDescending(r => r.Title.Title.PositionSeconds).First())
            .ToList();
        resumeSkipped += resumeTitles.Count - picked.Count;
        foreach (var (title, id) in picked)
        {
            var item = input.Items.GetValueOrDefault(id);
            var row = input.Rows.GetValueOrDefault(id);
            var duration = item?.DurationSeconds ?? title.Title.DurationSeconds;
            var position = title.Title.PositionSeconds;
            if (changes.ContainsKey(id) || row is { HasWatchState: true }
                || item is { Type: CatalogItemType.Episode, ShowId: { } show } && input.ShowsInProgress.Contains(show)
                || PlaybackRules.IsComplete(position, duration, null))
            {
                resumeSkipped++;
                continue;
            }
            changes[id] = new PlanChange
            {
                ItemId = id, Position = duration is > 0 ? Math.Min(position, duration.Value) : position, LastPlayedAt = Clamp(title.Title.LastPlayedAt, now),
                LastFileId = title.FileId,
            };
            resumed++;
        }

        // ---- seasons and shows carry the latest play below them ----
        var stamps = new Dictionary<int, DateTime>();
        foreach (var change in changes.Values)
        {
            if (change.LastPlayedAt is not { } at || !input.Items.TryGetValue(change.ItemId, out var item)) continue;
            foreach (var ancestor in new[] { item.SeasonId, item.ShowId }.OfType<int>())
                if (!stamps.TryGetValue(ancestor, out var stamped) || at > stamped) stamps[ancestor] = at;
        }

        var counts = new WatchPlanCounts
        {
            Watched = watched, InProgress = inProgress, Unmatched = unmatched, NotVisible = notVisible, NewlyWatched = newly, AlreadyWatched = already,
            KeptUnwatched = keptUnwatched, KeptInProgress = keptInProgress, ResumeImported = resumed, ResumeSkipped = resumeSkipped,
        };
        return new WatchPlan(changes.Values.OrderBy(c => c.ItemId).ToList(), stamps, counts, unmatchedNames, markOnly);
    }

    /// <summary>
    ///     Applies <paramref name="plan"/> to the profile's rows (<paramref name="ensure"/> loads or creates one): values only move
    ///     forward. The <see cref="WatchImportMark"/> rows of <see cref="WatchPlan.Marked"/> are the caller's.
    /// </summary>
    /// <param name="plan"> The plan. </param>
    /// <param name="ensure"> The profile's row of an item (created when missing). </param>
    /// <param name="now"> UTC now (<see cref="UserItemState.UpdatedAt"/>). </param>
    public static void Apply(WatchPlan plan, Func<int, UserItemState> ensure, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(ensure);
        foreach (var change in plan.Changes)
        {
            var row = ensure(change.ItemId);
            if (change.Complete)
            {
                row.Completed       = true;
                row.PositionSeconds = 0;
            }
            else if (change.Position is { } position && !row.Completed)
            {
                row.PositionSeconds = position;
                if (change.LastFileId != null) row.LastFileId = change.LastFileId;
            }
            if (change.PlayCount is { } plays && plays > row.PlayCount) row.PlayCount = plays;
            if (IsLater(change.LastPlayedAt, row.LastPlayedAt)) row.LastPlayedAt = change.LastPlayedAt;
            row.UpdatedAt = now;
        }
        foreach (var (id, at) in plan.Stamps)
        {
            var row = ensure(id);
            if (!IsLater(at, row.LastPlayedAt)) continue;
            row.LastPlayedAt = at;
            row.UpdatedAt    = now;
        }
    }

    private static PlanChange Completion(int id, PlanRow? row, (DateTime? At, int Plays, int? FileId) source) => new()
    {
        ItemId = id, Complete = true, PlayCount = Math.Max(Math.Max(row?.PlayCount ?? 0, source.Plays), 1), LastPlayedAt = source.At, Mark = true,
    };

    /// <summary> A source date as UTC, never in the future, never before 1990 (a source's "never" placeholder). </summary>
    private static DateTime? Clamp(DateTime? at, DateTime now)
    {
        if (at is not { } value) return null;
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        if (utc < Earliest) return null;
        return utc > now ? now : utc;
    }

    private static DateTime? Later(DateTime? a, DateTime? b) => IsLater(b, a) ? b : a;

    private static bool IsLater(DateTime? candidate, DateTime? than) => candidate is { } c && (than == null || c > than.Value);
}
