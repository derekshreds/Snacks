using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Api.State;

/// <summary> What the resolver knows about one episode of a show for one profile. </summary>
/// <param name="Id"> Episode id. </param>
/// <param name="ShowId"> Its show. </param>
/// <param name="Season"> Season number (0 = specials). </param>
/// <param name="Index"> Episode number (<see langword="null"/> for unnumbered specials). </param>
/// <param name="SortTitle"> Tiebreak for unnumbered episodes. </param>
/// <param name="Available"> Whether a file is available. </param>
/// <param name="DefaultFileId"> Its default version (a multi-episode file is shared by several episodes). </param>
/// <param name="Completed"> Watched by the profile. </param>
/// <param name="PositionSeconds"> Resume position. </param>
/// <param name="LastPlayedAt"> Last play by the profile. </param>
/// <param name="DurationSeconds"> Duration of its default version. </param>
/// <param name="Details"> What a card shows of it (<see cref="NextUpResolver.LoadDecisiveAsync"/> reads them; <see langword="null"/> elsewhere). </param>
public sealed record EpisodeFacts(int Id, int ShowId, int Season, int? Index, string SortTitle, bool Available, int? DefaultFileId,
                                  bool Completed, double PositionSeconds, DateTime? LastPlayedAt, double? DurationSeconds = null,
                                  EpisodeDetails? Details = null);

/// <summary>
///     What <c>/home</c> shows of a NextUp episode besides <see cref="EpisodeFacts"/> (read with the decisive
///     episodes instead of in a statement of their own).
/// </summary>
/// <param name="Title"> Title. </param>
/// <param name="ParentIndex"> Season number as stored (<see langword="null"/> when unknown; <see cref="EpisodeFacts.Season"/> reads it as 0). </param>
/// <param name="RuntimeMinutes"> Runtime. </param>
/// <param name="ReleaseDate"> Air date. </param>
/// <param name="InMyList"> On the profile's list. </param>
/// <param name="PlayCount"> The profile's plays. </param>
public sealed record EpisodeDetails(string Title, int? ParentIndex, int? RuntimeMinutes, DateOnly? ReleaseDate, bool InMyList, int PlayCount);

/// <summary> The episode to play next in a show. </summary>
/// <param name="EpisodeId"> The episode. </param>
/// <param name="Resume"> Whether it is the in-progress episode (resume at <paramref name="PositionSeconds"/>). </param>
/// <param name="PositionSeconds"> Where to resume (0 unless <paramref name="Resume"/>). </param>
public sealed record NextUpPick(int EpisodeId, bool Resume, double PositionSeconds);

/// <summary>
///     The one NextUp rule, shared by Continue watching, the show page's <c>nextEpisode</c>, the hero's play
///     target, <c>StateChange.nextEpisode</c> and a playback session's <c>next</c>:
///     <list type="number">
///         <item>an <b>in-progress</b> episode (position &gt; 0, not completed) wins — the most recently played one, specials
///               included (resume);</item>
///         <item>otherwise the <b>anchor</b> is the most recently completed <em>regular</em> episode (season ≥ 1; ties go to
///               the later episode, so marking a season watched continues after its last episode). The next episode is the
///               first regular episode after the anchor in (season, episode) order that is not completed, is available, and
///               is not covered by the anchor's own file (a multi-episode file <c>S01E02-E03</c> watched as E02 continues
///               at E04). Missing numbers are simply skipped; none left → <see langword="null"/> (caught up);</item>
///         <item>specials are never "next" unless in progress: with only specials completed, the next episode is the first
///               regular episode not completed;</item>
///         <item>with no activity at all, <see langword="null"/> — or, when <c>firstWhenUnwatched</c>, the first available
///               regular episode (else the first available special): the show page's and hero's "Play S1 · E1".
///               Activity is a completed or in-progress episode: a show marked unwatched again keeps its last-played
///               stamps but has none, so it leaves Continue watching.</item>
///     </list>
///     Episodes come from <see cref="PlayerPolicy"/> (a hidden episode is never picked).
/// </summary>
public static class NextUpResolver
{
    /// <summary> The pure rule over one show's episodes. </summary>
    /// <param name="episodes"> Every visible episode of the show with the profile's state. </param>
    /// <param name="firstWhenUnwatched"> Return the first episode when the profile never watched the show. </param>
    public static NextUpPick? Pick(IReadOnlyList<EpisodeFacts> episodes, bool firstWhenUnwatched)
    {
        ArgumentNullException.ThrowIfNull(episodes);
        if (episodes.Count == 0) return null;
        var ordered = InOrder(episodes);

        EpisodeFacts? resume = null;
        var resumeAt = -1;
        for (var i = 0; i < ordered.Count; i++)
        {
            var e = ordered[i];
            if (e.PositionSeconds <= 0 || e.Completed) continue;
            if (resume == null || Later(e.LastPlayedAt, i, resume.LastPlayedAt, resumeAt)) { resume = e; resumeAt = i; }
        }
        if (resume != null) return new NextUpPick(resume.Id, true, resume.PositionSeconds);

        var regular = ordered.Where(e => e.Season > 0).ToList();
        EpisodeFacts? anchor = null;
        var anchorAt = -1;
        for (var i = 0; i < regular.Count; i++)
        {
            var e = regular[i];
            if (!e.Completed) continue;
            if (anchor == null || Later(e.LastPlayedAt, i, anchor.LastPlayedAt, anchorAt)) { anchor = e; anchorAt = i; }
        }

        if (anchor != null)
        {
            for (var i = anchorAt + 1; i < regular.Count; i++)
            {
                var e = regular[i];
                if (e.Completed || !e.Available) continue;
                if (anchor.DefaultFileId != null && e.DefaultFileId == anchor.DefaultFileId) continue;
                return new NextUpPick(e.Id, false, 0);
            }
            return null;
        }

        // In-progress episodes returned above; what is left of "activity" is a completion (a last-played stamp alone is
        // what marking the show unwatched again leaves behind).
        var anyActivity = ordered.Any(e => e.Completed);
        if (!anyActivity && !firstWhenUnwatched) return null;
        var first = regular.FirstOrDefault(e => !e.Completed && e.Available);
        if (first != null) return new NextUpPick(first.Id, false, 0);
        if (anyActivity) return null;
        var special = ordered.FirstOrDefault(e => e.Available);
        return special == null ? null : new NextUpPick(special.Id, false, 0);
    }

    /// <summary> Episodes in play order: season, episode number (unnumbered last), sort title, id. </summary>
    /// <param name="episodes"> Episodes of one show. </param>
    public static List<EpisodeFacts> InOrder(IEnumerable<EpisodeFacts> episodes)
        => episodes.OrderBy(e => e.Season).ThenBy(e => e.Index ?? int.MaxValue).ThenBy(e => e.SortTitle, StringComparer.Ordinal).ThenBy(e => e.Id).ToList();

    /// <summary>
    ///     NextUp for each of <paramref name="showIds"/> (shows without one are absent): <see cref="Pick"/> over the few
    ///     episodes per show that can decide it (<see cref="LoadDecisiveAsync"/>) — the same answer as over every episode,
    ///     at a cost independent of the shows' length.
    /// </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="showIds"> Shows. </param>
    /// <param name="firstWhenUnwatched"> See <see cref="Pick"/>. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<Dictionary<int, NextUpPick>> ResolveAsync(MediaServerDbContext db, PlayerPrincipal principal, IReadOnlyCollection<int> showIds,
                                                                       bool firstWhenUnwatched, CancellationToken cancellationToken)
    {
        var episodes = await LoadDecisiveAsync(db, principal, showIds, cancellationToken);
        var picks = new Dictionary<int, NextUpPick>();
        foreach (var group in episodes.GroupBy(e => e.ShowId))
        {
            var pick = Pick(group.ToList(), firstWhenUnwatched);
            if (pick != null) picks[group.Key] = pick;
        }
        return picks;
    }

    /// <summary>
    ///     The visible episodes of <paramref name="showIds"/> that can decide <see cref="Pick"/>, with the profile's state —
    ///     at most three statements and a handful of rows per show, however long the show:
    ///     <list type="bullet">
    ///         <item>every in-progress episode (resume candidates);</item>
    ///         <item>the anchor — the regular episode completed most recently (ties: the later one in play order) — and the
    ///               first regular episode after it that is available, not completed and not on the anchor's file;</item>
    ///         <item>the first available regular episode, the first available special, and one completed episode (whether
    ///               the profile watched anything).</item>
    ///     </list>
    ///     Over this set <see cref="Pick"/> answers exactly as over every episode (a test pins the parity): every earlier
    ///     or later episode it would have looked at is either one of these or provably skipped. Without an anchor no regular
    ///     episode is completed, so the first available regular episode is also the first one not completed; it serves the
    ///     reset pick too (a caught-up show's "Play S1 · E1").
    /// </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="showIds"> Shows. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<List<EpisodeFacts>> LoadDecisiveAsync(MediaServerDbContext db, PlayerPrincipal principal, IReadOnlyCollection<int> showIds,
                                                                   CancellationToken cancellationToken)
    {
        if (showIds.Count == 0) return [];
        var ids      = showIds.Distinct().ToArray();
        var userId   = principal.UserId;
        var states   = db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == userId);
        var episodes = PlayerPolicy.Items(db, principal).Where(e => e.Type == CatalogItemType.Episode);

        // 1. Per show, the decisive episodes that need no anchor (one statement of correlated LIMIT 1 subqueries).
        var perShow = await PlayerPolicy.Items(db, principal)
            .Where(show => ids.Contains(show.Id) && show.Type == CatalogItemType.Show)
            .Select(show => new
            {
                Anchor = (from e in episodes
                          join s in states on e.Id equals s.CatalogItemId
                          where e.GrandparentId == show.Id && e.ParentIndex > 0 && s.Completed
                          orderby s.LastPlayedAt descending, e.ParentIndex descending, (e.Index ?? int.MaxValue) descending, e.SortTitle descending,
                                  e.Id descending
                          select (int?)e.Id).FirstOrDefault(),
                FirstRegular = episodes.Where(e => e.GrandparentId == show.Id && e.ParentIndex > 0 && e.IsAvailable)
                                       .OrderBy(e => e.ParentIndex).ThenBy(e => e.Index ?? int.MaxValue).ThenBy(e => e.SortTitle).ThenBy(e => e.Id)
                                       .Select(e => (int?)e.Id).FirstOrDefault(),
                FirstSpecial = episodes.Where(e => e.GrandparentId == show.Id && (e.ParentIndex ?? 0) == 0 && e.IsAvailable)
                                       .OrderBy(e => e.Index ?? int.MaxValue).ThenBy(e => e.SortTitle).ThenBy(e => e.Id)
                                       .Select(e => (int?)e.Id).FirstOrDefault(),
                AnyCompleted = (from e in episodes
                                join s in states on e.Id equals s.CatalogItemId
                                where e.GrandparentId == show.Id && s.Completed
                                select (int?)e.Id).FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);
        var decisive = perShow.SelectMany(p => new[] { p.Anchor, p.FirstRegular, p.FirstSpecial, p.AnyCompleted })
                              .OfType<int>().ToHashSet();

        // 2. After each anchor: the first regular episode in play order that is available, not completed, not on its file.
        var anchors = perShow.Select(p => p.Anchor).OfType<int>().ToArray();
        if (anchors.Length > 0)
        {
            // (GrandparentId ?? 0: a plain, indexable equality — nullable-to-nullable gets an "or both null" arm that is not.)
            var next = await episodes.Where(a => anchors.Contains(a.Id) && a.GrandparentId != null)
                .Select(a => episodes.Where(e => e.GrandparentId == (a.GrandparentId ?? 0) && e.ParentIndex > 0 && e.IsAvailable
                                                 && !states.Any(s => s.CatalogItemId == e.Id && s.Completed)
                                                 && (a.DefaultFileId == null || e.DefaultFileId != a.DefaultFileId)
                                                 && (e.ParentIndex > a.ParentIndex
                                                     || (e.ParentIndex == a.ParentIndex
                                                         && ((e.Index ?? int.MaxValue) > (a.Index ?? int.MaxValue)
                                                             || ((e.Index ?? int.MaxValue) == (a.Index ?? int.MaxValue)
                                                                 && (string.Compare(e.SortTitle, a.SortTitle) > 0
                                                                     || (e.SortTitle == a.SortTitle && e.Id > a.Id)))))))
                                     .OrderBy(e => e.ParentIndex).ThenBy(e => e.Index ?? int.MaxValue).ThenBy(e => e.SortTitle).ThenBy(e => e.Id)
                                     .Select(e => (int?)e.Id).FirstOrDefault())
                .ToListAsync(cancellationToken);
            decisive.UnionWith(next.OfType<int>());
        }

        // 3. Their facts, plus every in-progress episode of the shows (one statement). The in-progress ones are
        //    found from this profile's state rows, not by reading every episode of every show (8.5 ms of /home on a large catalog).
        //    With what a Home card shows of the episode picked (EpisodeDetails; a handful of rows per show).
        var wanted = decisive.ToArray();
        // (By id alone: these are the shows' episodes — a type term would steer SQLite to the type index, every episode.)
        var named = from e in PlayerPolicy.Items(db, principal)
                    where wanted.Contains(e.Id) && e.GrandparentId != null && ids.Contains(e.GrandparentId!.Value)
                    join state in states on e.Id equals state.CatalogItemId into joined
                    from s in joined.DefaultIfEmpty()
                    select new
                    {
                        e.Id, Show = e.GrandparentId!.Value, Season = e.ParentIndex ?? 0, e.Index, e.SortTitle, e.IsAvailable, e.DefaultFileId,
                        Completed = s != null && s.Completed, Position = s != null ? s.PositionSeconds : 0, LastPlayedAt = s != null ? s.LastPlayedAt : null,
                        e.DurationSeconds, e.Title, e.ParentIndex, e.RuntimeMinutes, e.ReleaseDate,
                        InMyList = s != null && s.InMyList, PlayCount = s != null ? s.PlayCount : 0,
                    };
        var playing = from s in states
                      where s.PositionSeconds > 0 && !s.Completed
                      join e in PlayerPolicy.Items(db, principal) on s.CatalogItemId equals e.Id
                      where e.GrandparentId != null && ids.Contains(e.GrandparentId!.Value)
                      select new
                      {
                          e.Id, Show = e.GrandparentId!.Value, Season = e.ParentIndex ?? 0, e.Index, e.SortTitle, e.IsAvailable, e.DefaultFileId,
                          Completed = s.Completed, Position = s.PositionSeconds, LastPlayedAt = s.LastPlayedAt,
                          e.DurationSeconds, e.Title, e.ParentIndex, e.RuntimeMinutes, e.ReleaseDate,
                          s.InMyList, s.PlayCount,
                      };
        var rows = await named.Concat(playing).ToListAsync(cancellationToken);
        return rows.DistinctBy(r => r.Id)
                   .Select(r => new EpisodeFacts(r.Id, r.Show, r.Season, r.Index, r.SortTitle, r.IsAvailable, r.DefaultFileId, r.Completed, r.Position,
                                                 r.LastPlayedAt, r.DurationSeconds,
                                                 new EpisodeDetails(r.Title, r.ParentIndex, r.RuntimeMinutes, r.ReleaseDate, r.InMyList, r.PlayCount)))
                   .ToList();
    }

    /// <summary>
    ///     Every visible episode of <paramref name="showIds"/> with the profile's state (one query) — linear in the shows'
    ///     length; the reference <see cref="LoadDecisiveAsync"/> is tested against. Request paths use the bounded loader.
    /// </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="showIds"> Shows. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<List<EpisodeFacts>> LoadEpisodesAsync(MediaServerDbContext db, PlayerPrincipal principal, IReadOnlyCollection<int> showIds,
                                                                   CancellationToken cancellationToken)
    {
        if (showIds.Count == 0) return [];
        var ids    = showIds.Distinct().ToArray();
        var userId = principal.UserId;
        var states = db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == userId);
        return await (from e in PlayerPolicy.Items(db, principal)
                      where e.Type == CatalogItemType.Episode && e.GrandparentId != null && ids.Contains(e.GrandparentId!.Value)
                      join state in states on e.Id equals state.CatalogItemId into joined
                      from s in joined.DefaultIfEmpty()
                      select new EpisodeFacts(e.Id, e.GrandparentId!.Value, e.ParentIndex ?? 0, e.Index, e.SortTitle, e.IsAvailable, e.DefaultFileId,
                                              s != null && s.Completed, s != null ? s.PositionSeconds : 0, s != null ? s.LastPlayedAt : null,
                                              e.DurationSeconds))
            .ToListAsync(cancellationToken);
    }

    private static bool Later(DateTime? candidate, int candidateAt, DateTime? current, int currentAt)
    {
        var a = candidate ?? DateTime.MinValue;
        var b = current ?? DateTime.MinValue;
        return a > b || (a == b && candidateAt > currentAt);
    }
}
