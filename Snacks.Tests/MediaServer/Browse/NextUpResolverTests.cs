using FluentAssertions;
using Snacks.MediaServer.Api.State;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary> The one NextUp rule (pure): in-progress first, then after the last completed regular episode; specials, gaps, multi-episode files. </summary>
public sealed class NextUpResolverTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static EpisodeFacts E(int id, int season, int? index, bool completed = false, double position = 0, int? playedHour = null,
                                  bool available = true, int? file = null)
        => new(id, 1, season, index, $"episode {index}", available, file ?? id, completed, position, playedHour is { } h ? T0.AddHours(h) : null);

    [Fact]
    public void An_in_progress_episode_wins_over_later_completed_ones()
    {
        var pick = NextUpResolver.Pick([E(1, 1, 1, completed: true, playedHour: 1), E(2, 1, 2, position: 300, playedHour: 2), E(3, 1, 3, completed: true, playedHour: 5),
                                        E(4, 1, 4)], firstWhenUnwatched: false);
        pick.Should().Be(new NextUpPick(2, true, 300));
    }

    [Fact]
    public void The_most_recently_played_in_progress_episode_is_resumed_specials_included()
    {
        var pick = NextUpResolver.Pick([E(1, 1, 1, position: 100, playedHour: 1), E(9, 0, 1, position: 50, playedHour: 3)], firstWhenUnwatched: false);
        pick.Should().Be(new NextUpPick(9, true, 50));
    }

    [Fact]
    public void After_the_last_completed_episode_comes_the_next_one_across_seasons()
    {
        var pick = NextUpResolver.Pick([E(1, 1, 1, completed: true, playedHour: 1), E(2, 1, 2, completed: true, playedHour: 2), E(3, 2, 1), E(4, 2, 2)], false);
        pick.Should().Be(new NextUpPick(3, false, 0));
    }

    [Fact]
    public void The_anchor_is_the_latest_play_not_the_highest_episode()
    {
        // Watched S1E5 long ago, then rewatched S1E2: continue after S1E2.
        var pick = NextUpResolver.Pick([E(1, 1, 1), E(2, 1, 2, completed: true, playedHour: 10), E(3, 1, 3), E(5, 1, 5, completed: true, playedHour: 1), E(6, 1, 6)], false);
        pick!.EpisodeId.Should().Be(3);
    }

    [Fact]
    public void Ties_in_play_time_go_to_the_later_episode_so_a_marked_season_continues_after_it()
    {
        var pick = NextUpResolver.Pick([E(1, 1, 1, completed: true, playedHour: 4), E(2, 1, 2, completed: true, playedHour: 4), E(3, 2, 1)], false);
        pick!.EpisodeId.Should().Be(3);
    }

    [Fact]
    public void Specials_are_never_next_unless_in_progress()
    {
        // A special completed last: the next regular episode after the last completed regular one.
        var pick = NextUpResolver.Pick([E(10, 0, 1), E(1, 1, 1, completed: true, playedHour: 1), E(11, 0, 2, completed: true, playedHour: 5), E(2, 1, 2)], false);
        pick!.EpisodeId.Should().Be(2);

        // Only specials watched: the first regular episode not completed.
        var onlySpecials = NextUpResolver.Pick([E(10, 0, 1, completed: true, playedHour: 1), E(1, 1, 1), E(2, 1, 2)], false);
        onlySpecials!.EpisodeId.Should().Be(1);
    }

    [Fact]
    public void Missing_episode_numbers_and_unavailable_episodes_are_skipped()
    {
        var pick = NextUpResolver.Pick([E(1, 1, 1, completed: true, playedHour: 1), E(2, 1, 2, available: false), E(4, 1, 4), E(5, 1, 5)], false);
        pick!.EpisodeId.Should().Be(4);
    }

    [Fact]
    public void A_multi_episode_file_watched_as_its_first_episode_continues_after_its_last()
    {
        // S01E02-E03 is one file (77) linked to episodes 2 and 3.
        var pick = NextUpResolver.Pick([E(1, 1, 1, completed: true, playedHour: 1), E(2, 1, 2, completed: true, playedHour: 2, file: 77), E(3, 1, 3, file: 77), E(4, 1, 4)], false);
        pick!.EpisodeId.Should().Be(4);
    }

    [Fact]
    public void A_completed_show_has_no_next_episode_and_earlier_gaps_are_not_revisited()
    {
        NextUpResolver.Pick([E(1, 1, 1, completed: true, playedHour: 1), E(2, 1, 2, completed: true, playedHour: 2)], firstWhenUnwatched: true).Should().BeNull();
        NextUpResolver.Pick([E(1, 1, 1), E(2, 1, 2, completed: true, playedHour: 2)], false).Should().BeNull();
    }

    [Fact]
    public void A_last_played_stamp_alone_is_not_activity()
    {
        // What marking a show unwatched again leaves behind: stamps, no completion, no position.
        var unwatched = new[] { E(1, 1, 1, playedHour: 3), E(2, 1, 2, playedHour: 3), E(10, 0, 1, playedHour: 2) };
        NextUpResolver.Pick(unwatched, firstWhenUnwatched: false).Should().BeNull("nothing completed or in progress: no Continue card");
        NextUpResolver.Pick(unwatched, firstWhenUnwatched: true).Should().Be(new NextUpPick(1, false, 0), "the show page still starts at S1 · E1");
    }

    [Fact]
    public void Without_activity_only_the_show_page_gets_the_first_episode()
    {
        var episodes = new[] { E(10, 0, 1), E(1, 1, 1, available: false), E(2, 1, 2), E(3, 2, 1) };
        NextUpResolver.Pick(episodes, firstWhenUnwatched: false).Should().BeNull();
        NextUpResolver.Pick(episodes, firstWhenUnwatched: true).Should().Be(new NextUpPick(2, false, 0));
        NextUpResolver.Pick([E(10, 0, 1), E(11, 0, 2)], firstWhenUnwatched: true)!.EpisodeId.Should().Be(10, "a specials-only show starts at its first special");
    }

    [Fact]
    public void Play_order_is_season_then_number_with_unnumbered_episodes_last()
    {
        var ordered = NextUpResolver.InOrder([E(5, 2, 1), E(4, 1, null), E(3, 1, 2), E(2, 1, 1), E(1, 0, 1)]);
        ordered.Select(e => e.Id).Should().Equal(1, 2, 3, 4, 5);
    }
}
