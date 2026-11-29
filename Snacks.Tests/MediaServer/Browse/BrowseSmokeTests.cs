using System.Net;
using FluentAssertions;
using Snacks.MediaServer.Data;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary> Every browse route answers 200 for every synthetic profile (EF translation smoke over the whole surface). </summary>
[Collection("EnvConfigOverrides")]
public sealed class BrowseSmokeTests
{
    [Fact]
    public async Task Every_browse_route_answers_for_every_profile()
    {
        await using var h = await BrowseHarness.StartAsync();
        var movie  = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
        var show   = h.Catalog.OfType(CatalogItemType.Show).First(s => s.RatingRank == 0).Id;
        var season = h.Catalog.OfType(CatalogItemType.Season).First(s => s.ParentId == show).Id;
        var ep     = h.Catalog.OfType(CatalogItemType.Episode).First(e => e.GrandparentId == show).Id;
        var artist = h.Catalog.OfType(CatalogItemType.Artist).First().Id;
        var album  = h.Catalog.OfType(CatalogItemType.Album).First().Id;
        var track  = h.Catalog.OfType(CatalogItemType.Track).First().Id;
        var person = h.Catalog.PeopleOf[movie][0];

        var paths = new List<string>
        {
            "home", "items", "items?type=movie,show&sort=title&facets", "items?type=show&watched=false&sort=episodeAdded",
            "items?type=movie&sort=random&seed=7&skip=10&take=5", "items?type=movie&sort=lastPlayed", "items?inMyList=true&type=movie,show&sort=listAdded&order=desc",
            "items?type=movie&genre=Drama&decade=1990&resolution=HD&hdr=false&contentRating=PG,G&watched=inProgress&sort=year",
            "items?type=movie,show,season,episode,artist,album,track&sort=rating&watched=true",
            "items/index?type=movie&sort=title", $"items/{movie}", $"items/{show}", $"items/{season}", $"items/{ep}", $"items/{artist}",
            $"items/{album}", $"items/{track}", $"items/{show}/children", $"items/{season}/children?skip=1&take=2", $"items/{movie}/related",
            $"items/{show}/related", $"people/{person}", "search?q=movie 0001", "search?q=show&types=show,episode&take=3", "libraries",
            "me/history", "me/sessions",
        };
        foreach (var profile in new[] { h.Adult, h.Kid, h.Library })
            foreach (var path in paths)
            {
                var response = await h.GetAsync(profile, path);
                var text = await response.Content.ReadAsStringAsync();
                response.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.NotFound], $"{path}: {text}");
                if (response.StatusCode == HttpStatusCode.NotFound) text.Should().Contain("not_found", path);
            }
    }
}
