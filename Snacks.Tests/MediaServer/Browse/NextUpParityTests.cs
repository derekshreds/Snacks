using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.State;
using Snacks.MediaServer.Data;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     The bounded NextUp loader answers exactly like <see cref="NextUpResolver.Pick"/> over every episode
///     of a show: random watch states (completions with tied timestamps, progress, stamps left by un-watching) over shows
///     with specials, unnumbered and unavailable episodes and shared multi-episode files, for three policies.
/// </summary>
public sealed class NextUpParityTests
{
    [Fact]
    public async Task The_bounded_loader_picks_exactly_what_the_whole_show_picks()
    {
        using var data = await BrowseDatabase.CreateAsync(new SyntheticCatalogSpec(Movies: 2, Shows: 8, SeasonsPerShow: 3, EpisodesPerSeason: 6,
                                                                                   Albums: 1, TracksPerAlbum: 1));
        var catalog = data.Catalog;
        var shows   = catalog.OfType(CatalogItemType.Show).Select(s => s.Id).ToArray();
        var random  = new Random(20261029);

        // Shape the shows: season 3's last two episodes become specials, one unnumbered episode per show, some episodes
        // unavailable, and a two-episode file per show.
        var specials = new HashSet<int>();
        await using (var db = data.Context())
        {
            foreach (var show in shows)
            {
                var episodes = catalog.OfType(CatalogItemType.Episode).Where(e => e.GrandparentId == show).ToList();
                var lastSeason = episodes[^1].ParentId;
                var last       = episodes.Where(e => e.ParentId == lastSeason).ToList();
                int special = last[^1].Id, unnumberedSpecial = last[^2].Id, unnumbered = episodes[8].Id, offlineA = episodes[3].Id, offlineB = episodes[10].Id;
                int sharing = episodes[5].Id, sharedFile = catalog.FileOf[episodes[4].Id];
                specials.Add(special);
                specials.Add(unnumberedSpecial);
                await db.CatalogItems.Where(e => e.Id == special).ExecuteUpdateAsync(u => u.SetProperty(e => e.ParentIndex, 0).SetProperty(e => e.Index, 1));
                await db.CatalogItems.Where(e => e.Id == unnumberedSpecial).ExecuteUpdateAsync(u => u.SetProperty(e => e.ParentIndex, 0).SetProperty(e => e.Index, (int?)null));
                await db.CatalogItems.Where(e => e.Id == unnumbered).ExecuteUpdateAsync(u => u.SetProperty(e => e.Index, (int?)null).SetProperty(e => e.SortTitle, "zz unnumbered"));
                await db.CatalogItems.Where(e => e.Id == offlineA || e.Id == offlineB).ExecuteUpdateAsync(u => u.SetProperty(e => e.IsAvailable, false));
                await db.CatalogItems.Where(e => e.Id == sharing).ExecuteUpdateAsync(u => u.SetProperty(e => e.DefaultFileId, sharedFile));
            }
        }

        var principals = new[]
        {
            TestPolicies.Principal(1, TestPolicies.Adult),
            TestPolicies.Principal(1, new PlayerViewerPolicy(null, 10, true, true, [])),
            TestPolicies.Principal(1, TestPolicies.KidsLibrary(catalog.KidsLibraryId)),
        };
        var stamps = Enumerable.Range(0, 4).Select(h => new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc).AddHours(h)).ToArray();
        var allEpisodes = catalog.OfType(CatalogItemType.Episode).Select(e => (e.Id, Show: e.GrandparentId!.Value)).ToArray();

        for (var round = 0; round < 150; round++)
        {
            await using (var db = data.Context())
            {
                await db.UserItemStates.Where(s => s.PlayerUserId == 1).ExecuteDeleteAsync();
                // Per show: anything (0), only specials touched (1), or nothing completed — progress and stamps only (2).
                var modes = shows.ToDictionary(show => show, _ => random.Next(3));
                foreach (var (episode, show) in allEpisodes)
                {
                    var roll = random.Next(10);
                    if (roll < 4 || (modes[show] == 1 && !specials.Contains(episode))) continue;
                    if (modes[show] == 2 && roll is >= 4 and <= 7) roll = 9;
                    db.UserItemStates.Add(new UserItemState
                    {
                        PlayerUserId    = 1,
                        CatalogItemId   = episode,
                        Completed       = roll is 4 or 5 or 6 or 7,
                        PositionSeconds = roll == 8 ? 100 + random.Next(1000) : 0,
                        LastPlayedAt    = stamps[random.Next(stamps.Length)],   // ties on purpose; roll 9 = a stamp only (un-watched)
                        UpdatedAt       = stamps[0],
                    });
                }
                await db.SaveChangesAsync();
            }

            foreach (var principal in principals)
            {
                await using var db = data.Context();
                var whole    = (await NextUpResolver.LoadEpisodesAsync(db, principal, shows, default)).GroupBy(e => e.ShowId).ToDictionary(g => g.Key, g => g.ToList());
                var decisive = (await NextUpResolver.LoadDecisiveAsync(db, principal, shows, default)).GroupBy(e => e.ShowId).ToDictionary(g => g.Key, g => g.ToList());
                foreach (var show in shows)
                {
                    var all  = whole.GetValueOrDefault(show, []);
                    var some = decisive.GetValueOrDefault(show, []);
                    some.Count.Should().BeLessThanOrEqualTo(all.Count);
                    foreach (var first in new[] { false, true })
                        NextUpResolver.Pick(some, first).Should().Be(NextUpResolver.Pick(all, first), $"round {round}, show {show}, first {first}, policy {principal.Policy!.Key}");
                    static List<EpisodeFacts> Reset(List<EpisodeFacts> list) => list.Select(e => e with { Completed = false, PositionSeconds = 0, LastPlayedAt = null }).ToList();
                    NextUpResolver.Pick(Reset(some), true).Should().Be(NextUpResolver.Pick(Reset(all), true), $"reset pick, round {round}, show {show}");
                }
                var resolved = await NextUpResolver.ResolveAsync(db, principal, shows, firstWhenUnwatched: false, default);
                resolved.Keys.Should().BeEquivalentTo(shows.Where(show => NextUpResolver.Pick(whole.GetValueOrDefault(show, []), false) != null));
            }
        }
    }
}
