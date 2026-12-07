using FluentAssertions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.WatchImport;
using Xunit;

namespace Snacks.Tests.MediaServer.WatchImport;

/// <summary>
///     The watch-history import's decisions — additive: watched there becomes watched here with the source's date and plays,
///     nothing is un-marked, an un-watch in Snacks is respected, resume positions only where Snacks has no state for the title or
///     its show, values only move forward. Pure.
/// </summary>
public sealed class WatchImportPlannerTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    // Movies 1–4; show 100 with season 110: episodes 111–114; show 200 / season 210: episode 211.
    private static readonly Dictionary<int, PlanItem> Items = new()
    {
        [1] = new(1, CatalogItemType.Movie, null, null, 6000),
        [2] = new(2, CatalogItemType.Movie, null, null, 6000),
        [3] = new(3, CatalogItemType.Movie, null, null, 6000),
        [4] = new(4, CatalogItemType.Movie, null, null, 6000),
        [111] = new(111, CatalogItemType.Episode, 110, 100, 1800),
        [112] = new(112, CatalogItemType.Episode, 110, 100, 1800),
        [113] = new(113, CatalogItemType.Episode, 110, 100, 1800),
        [114] = new(114, CatalogItemType.Episode, 110, 100, 1800),
        [211] = new(211, CatalogItemType.Episode, 210, 200, 1800),
    };

    private static MatchedTitle Watched(int? item, DateTime? at, int plays = 1, string title = "T")
        => new(new SourceTitle { Kind = SourceTitleKind.Movie, Title = title, Watched = true, PlayCount = plays, LastPlayedAt = at }, item is { } id ? [id] : [], null);

    private static MatchedTitle Resume(int item, double position, DateTime? at, int? fileId = null)
        => new(new SourceTitle { Kind = Items[item].Type == CatalogItemType.Movie ? SourceTitleKind.Movie : SourceTitleKind.Episode, Title = "R", PositionSeconds = position, LastPlayedAt = at },
               [item], fileId);

    private static WatchPlan Plan(IEnumerable<MatchedTitle> titles, Dictionary<int, PlanRow>? rows = null, Dictionary<int, DateTime>? marks = null,
                                  HashSet<int>? showsInProgress = null, HashSet<int>? visible = null)
        => WatchImportPlanner.Plan(new PlanInput
        {
            Titles = titles.ToList(), Items = Items, Visible = visible ?? Items.Keys.ToHashSet(), Rows = rows ?? [], Marks = marks ?? [],
            ShowsInProgress = showsInProgress ?? [], Now = Now,
        });

    [Fact]
    public void A_title_watched_there_becomes_watched_with_its_date_and_plays_and_is_marked()
    {
        var at = Now.AddDays(-30);
        var plan = Plan([Watched(1, at, plays: 3)]);
        plan.Changes.Should().ContainSingle().Which.Should().BeEquivalentTo(new PlanChange { ItemId = 1, Complete = true, PlayCount = 3, LastPlayedAt = at, Mark = true });
        plan.Counts.Should().BeEquivalentTo(new WatchPlanCounts { Watched = 1, NewlyWatched = 1 });
    }

    [Fact]
    public void Nothing_watched_in_snacks_is_ever_unmarked_and_its_values_only_move_forward()
    {
        var rows = new Dictionary<int, PlanRow>
        {
            [1] = new(true, 0, 5, Now.AddDays(-1), Now.AddDays(-1)),       // watched more, more recently here
            [2] = new(true, 0, 1, Now.AddDays(-100), Now.AddDays(-100)),  // watched here long ago
        };
        var plan = Plan([Watched(1, Now.AddDays(-10), plays: 2), Watched(2, Now.AddDays(-5), plays: 4)], rows);
        plan.Counts.AlreadyWatched.Should().Be(2);
        plan.Changes.Should().ContainSingle("the first has nothing newer to add").Which.Should().BeEquivalentTo(new PlanChange { ItemId = 2, PlayCount = 4, LastPlayedAt = Now.AddDays(-5), Mark = true });
        plan.Changes.Should().OnlyContain(c => !c.Complete && c.Position == null, "never a change of state for a watched title");
        plan.MarkOnly.Should().Equal([1], "marked without touching its row, so an un-watch in Snacks later is respected for it too");
        plan.Marked.Should().BeEquivalentTo([1, 2]);

        // Marked before: nothing more to record.
        Plan([Watched(1, Now.AddDays(-10), plays: 2)], rows, marks: new Dictionary<int, DateTime> { [1] = Now.AddDays(-30) }).MarkOnly.Should().BeEmpty();

        // Applied, values never go back: a lower play count or an older date leave the row as it is.
        var state = new UserItemState { CatalogItemId = 2, Completed = true, PlayCount = 9, LastPlayedAt = Now };
        WatchImportPlanner.Apply(plan, _ => state, Now);
        (state.Completed, state.PlayCount, state.LastPlayedAt).Should().Be((true, 9, (DateTime?)Now));
    }

    [Fact]
    public void A_title_the_import_marked_and_the_profile_unwatched_stays_unwatched_unless_watched_there_again_after()
    {
        var marked = Now.AddDays(-20);
        var unwatched = Now.AddDays(-10);
        var rows = new Dictionary<int, PlanRow> { [1] = new(false, 0, 0, null, unwatched), [2] = new(false, 0, 0, null, unwatched) };
        var marks = new Dictionary<int, DateTime> { [1] = marked, [2] = marked };
        var plan = Plan([Watched(1, Now.AddDays(-25)), Watched(2, Now.AddDays(-2))], rows, marks);
        plan.Counts.KeptUnwatched.Should().Be(1);
        plan.Counts.NewlyWatched.Should().Be(1);
        plan.Changes.Should().ContainSingle().Which.ItemId.Should().Be(2, "watched there after it was un-watched here");
    }

    [Fact]
    public void A_title_in_progress_in_snacks_more_recently_stays_in_progress_with_its_play_counted_else_it_is_completed()
    {
        var rows = new Dictionary<int, PlanRow>
        {
            [1] = new(false, 1200, 0, Now.AddDays(-1), Now.AddDays(-1)),    // re-watch here, after the source's watch
            [2] = new(false, 1200, 0, Now.AddDays(-30), Now.AddDays(-30)),  // started here, finished there later
        };
        var plan = Plan([Watched(1, Now.AddDays(-5)), Watched(2, Now.AddDays(-5))], rows);
        plan.Counts.KeptInProgress.Should().Be(1);
        plan.Counts.NewlyWatched.Should().Be(1);
        plan.Changes.Single(c => c.ItemId == 1).Should().BeEquivalentTo(new PlanChange { ItemId = 1, PlayCount = 1 });
        plan.Changes.Single(c => c.ItemId == 2).Complete.Should().BeTrue();
    }

    [Fact]
    public void A_resume_point_comes_over_only_where_snacks_has_no_state_for_the_title_or_its_show()
    {
        var rows = new Dictionary<int, PlanRow>
        {
            [2] = new(false, 900, 0, Now.AddDays(-3), Now.AddDays(-3)),     // in progress here already
            [3] = new(true, 0, 1, Now.AddDays(-50), Now.AddDays(-50)),      // watched here
        };
        var plan = Plan([
            Resume(1, 1500, Now.AddDays(-2), fileId: 77),       // nothing here: imported, with its version
            Resume(2, 3000, Now.AddDays(-1)),                   // Snacks' own resume point wins
            Resume(3, 3000, Now.AddDays(-1)),                   // watched here
            Resume(111, 600, Now.AddDays(-4)),                  // show 100 has an episode in progress here
            Resume(211, 700, Now.AddDays(-4)),                  // show 200: imported
        ], rows, showsInProgress: [100]);
        plan.Changes.Select(c => c.ItemId).Should().BeEquivalentTo([1, 211]);
        plan.Changes.Single(c => c.ItemId == 1).Should().BeEquivalentTo(new PlanChange { ItemId = 1, Position = 1500, LastPlayedAt = Now.AddDays(-2), LastFileId = 77 });
        plan.Counts.Should().BeEquivalentTo(new WatchPlanCounts { InProgress = 5, ResumeImported = 2, ResumeSkipped = 3 });
    }

    [Fact]
    public void One_resume_point_per_show_the_latest_and_never_one_at_the_end()
    {
        var plan = Plan([Resume(111, 600, Now.AddDays(-9)), Resume(112, 300, Now.AddDays(-1)), Resume(4, 5900, Now.AddDays(-1))]);
        plan.Changes.Should().ContainSingle().Which.ItemId.Should().Be(112, "the show's latest; the movie at 98 % is at its end");
        plan.Counts.ResumeSkipped.Should().Be(2);
    }

    [Fact]
    public void Titles_the_profile_may_not_see_or_that_matched_nothing_are_left_alone_and_counted()
    {
        var plan = Plan([Watched(1, Now), Watched(null, Now, title: "Unknown Film"), Resume(2, 100, Now)], visible: [3]);
        plan.Changes.Should().BeEmpty();
        plan.Counts.NotVisible.Should().Be(2);
        plan.Counts.Unmatched.Should().Be(1);
        plan.Unmatched.Should().Equal("Unknown Film");
    }

    [Fact]
    public void Seasons_and_shows_carry_the_latest_play_below_them_and_source_dates_never_lie_in_the_future()
    {
        var plan = Plan([Watched(111, Now.AddDays(-3)), Watched(112, Now.AddDays(5)), Watched(211, new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc))]);
        plan.Changes.Single(c => c.ItemId == 112).LastPlayedAt.Should().Be(Now, "clamped to now");
        plan.Changes.Single(c => c.ItemId == 211).LastPlayedAt.Should().BeNull("a source's 'never' placeholder is no date");
        plan.Stamps.Should().BeEquivalentTo(new Dictionary<int, DateTime> { [110] = Now, [100] = Now });

        var rows = new Dictionary<int, UserItemState>();
        UserItemState Ensure(int id) => rows.TryGetValue(id, out var row) ? row : rows[id] = new UserItemState { CatalogItemId = id };
        rows[100] = new UserItemState { CatalogItemId = 100, LastPlayedAt = Now.AddDays(1) };    // a later play below it here already
        WatchImportPlanner.Apply(plan, Ensure, Now);
        plan.Marked.Should().BeEquivalentTo([111, 112, 211]);
        rows[110].LastPlayedAt.Should().Be(Now);
        rows[100].LastPlayedAt.Should().Be(Now.AddDays(1), "never moved back");
        rows[111].Completed.Should().BeTrue();
    }
}
