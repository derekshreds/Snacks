using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Data;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     "More like this" stays full when the newest titles sharing a genre or keyword are ones the profile cannot be shown
///     the bounded candidate sources only count titles of the same type that are available and visible to
///     the profile, so newer R movies cannot crowd a kid's list empty, and newer shows (or movies matching more keywords)
///     cannot crowd out a title's own type. Each scenario gives the subject a single dedicated genre or keyword set, so the
///     only candidates are the ones the scenario places. Data is synthetic.
/// </summary>
public sealed class RelatedCandidateTests
{
    private static SyntheticCatalogSpec Spec => new(Movies: 360, Shows: 270, SeasonsPerShow: 1, EpisodesPerSeason: 1, Albums: 1, TracksPerAlbum: 1);

    private static readonly PlayerPrincipal Adult = TestPolicies.Principal(1, TestPolicies.Adult);
    private static readonly PlayerPrincipal Kid   = TestPolicies.Principal(2, TestPolicies.Kid);

    [Fact]
    public async Task A_kid_still_gets_related_titles_when_newer_titles_of_the_genre_are_rated_above_the_limit()
    {
        using var data = await BrowseDatabase.CreateAsync(Spec);
        var movies = data.Catalog.OfType(CatalogItemType.Movie).Select(m => m.Id).Order().ToList();
        var subject = movies[0];
        var family  = movies.Skip(1).Take(19).ToList();         // older, PG, available: what the kid may be offered
        var adults  = movies.TakeLast(301).ToList();            // newer, R: more than a whole candidate source

        await using (var db = data.Context())
        {
            await IsolateAsync(db, subject);
            await db.CatalogItems.Where(i => i.Id == subject || family.Contains(i.Id))
                    .ExecuteUpdateAsync(u => u.SetProperty(i => i.RatingRank, 8).SetProperty(i => i.RatingSystem, RatingSystem.Movie).SetProperty(i => i.IsAvailable, true));
            await db.CatalogItems.Where(i => adults.Contains(i.Id))
                    .ExecuteUpdateAsync(u => u.SetProperty(i => i.RatingRank, 17).SetProperty(i => i.RatingSystem, RatingSystem.Movie).SetProperty(i => i.IsAvailable, true));
            await TagAsync(db, "Related Probe Genre", [subject, .. family, .. adults]);
        }
        adults.Count.Should().BeGreaterThan(DetailQuery.RelatedCandidatesPerSource, "the newer R titles alone could fill the genre's candidates");

        var kid = await RelatedAsync(data, Kid, subject);
        kid.Should().HaveCount(DetailQuery.RelatedSize, "19 PG titles share the genre").And.OnlyContain(id => family.Contains(id));
        (await RelatedAsync(data, Adult, subject)).Should().HaveCount(DetailQuery.RelatedSize);
    }

    [Fact]
    public async Task Offline_titles_never_fill_the_candidates_or_the_list()
    {
        using var data = await BrowseDatabase.CreateAsync(Spec);
        var movies  = data.Catalog.OfType(CatalogItemType.Movie).Select(m => m.Id).Order().ToList();
        var subject = movies[0];
        var online  = movies.Skip(1).Take(15).ToList();         // older, available: what "More like this" may offer
        var offline = movies.TakeLast(300).ToList();            // newer, no available file: more than a whole candidate source

        await using (var db = data.Context())
        {
            await IsolateAsync(db, subject);
            // Every title is rated for the kid, so availability is the only thing that tells the two groups apart.
            await db.CatalogItems.Where(i => i.Id == subject || online.Contains(i.Id))
                    .ExecuteUpdateAsync(u => u.SetProperty(i => i.RatingRank, 8).SetProperty(i => i.RatingSystem, RatingSystem.Movie).SetProperty(i => i.IsAvailable, true));
            await db.CatalogItems.Where(i => offline.Contains(i.Id))
                    .ExecuteUpdateAsync(u => u.SetProperty(i => i.RatingRank, 8).SetProperty(i => i.RatingSystem, RatingSystem.Movie).SetProperty(i => i.IsAvailable, false));
            await TagAsync(db, "Related Probe Genre", [subject, .. online, .. offline]);
        }
        offline.Count.Should().BeGreaterThan(DetailQuery.RelatedCandidatesPerSource, "the newer offline titles alone could fill the genre's candidates");

        foreach (var principal in new[] { Adult, Kid })
        {
            var related = await RelatedAsync(data, principal, subject);
            related.Should().HaveCount(DetailQuery.RelatedSize, "15 available titles share the genre")
                   .And.OnlyContain(id => online.Contains(id), "an offline title is neither a candidate nor listed");
        }
    }

    [Fact]
    public async Task A_movie_still_gets_related_movies_when_newer_shows_share_its_genre()
    {
        using var data = await BrowseDatabase.CreateAsync(Spec);
        var movies  = data.Catalog.OfType(CatalogItemType.Movie).Where(m => m.Available).Select(m => m.Id).Order().ToList();
        var shows   = data.Catalog.OfType(CatalogItemType.Show).Select(s => s.Id).Order().ToList();
        var subject = movies[0];
        var others  = movies.Skip(1).Take(14).ToList();
        var newer   = shows.Take(250).ToList();
        newer.Should().OnlyContain(show => show > others.Max(), "shows are added after the movies");

        await using (var db = data.Context())
        {
            await IsolateAsync(db, subject);
            await TagAsync(db, "Related Probe Genre", [subject, .. others, .. newer]);
        }

        var related = await RelatedAsync(data, Adult, subject);
        related.Should().HaveCount(DetailQuery.RelatedSize, "14 available movies share the genre").And.OnlyContain(id => others.Contains(id));
    }

    [Fact]
    public async Task A_show_still_gets_related_shows_when_movies_match_more_of_its_keywords()
    {
        using var data = await BrowseDatabase.CreateAsync(Spec);
        var shows   = data.Catalog.OfType(CatalogItemType.Show).Select(s => s.Id).Order().ToList();
        var movies  = data.Catalog.OfType(CatalogItemType.Movie).Where(m => m.Available).Select(m => m.Id).Order().ToList();
        var subject = shows[0];
        var others  = shows.Skip(1).Take(15).ToList();
        var closer  = movies.Take(250).ToList();                // match both keywords: rank above every show

        await using (var db = data.Context())
        {
            await IsolateAsync(db, subject);
            var first  = new Keyword { Name = "related probe keyword one" };
            var second = new Keyword { Name = "related probe keyword two" };
            db.Keywords.AddRange(first, second);
            await db.SaveChangesAsync();
            db.ItemKeywords.AddRange(new ItemKeyword { KeywordId = first.Id, CatalogItemId = subject }, new ItemKeyword { KeywordId = second.Id, CatalogItemId = subject });
            foreach (var movie in closer)
                db.ItemKeywords.AddRange(new ItemKeyword { KeywordId = first.Id, CatalogItemId = movie }, new ItemKeyword { KeywordId = second.Id, CatalogItemId = movie });
            foreach (var show in others) db.ItemKeywords.Add(new ItemKeyword { KeywordId = first.Id, CatalogItemId = show });
            await db.SaveChangesAsync();
        }
        closer.Count.Should().BeGreaterThan(DetailQuery.RelatedCandidatesPerSource, "the movies alone could fill the keyword candidates");

        var related = await RelatedAsync(data, Adult, subject);
        related.Should().HaveCount(DetailQuery.RelatedSize, "15 shows share a keyword").And.OnlyContain(id => others.Contains(id));
    }

    [Fact]
    public async Task A_kid_still_gets_related_titles_when_titles_above_the_limit_match_more_keywords()
    {
        using var data = await BrowseDatabase.CreateAsync(Spec);
        var movies  = data.Catalog.OfType(CatalogItemType.Movie).Select(m => m.Id).Order().ToList();
        var subject = movies[0];
        var family  = movies.Skip(1).Take(15).ToList();
        var adults  = movies.TakeLast(250).ToList();            // match both keywords: rank above every PG title

        await using (var db = data.Context())
        {
            await IsolateAsync(db, subject);
            await db.CatalogItems.Where(i => i.Id == subject || family.Contains(i.Id))
                    .ExecuteUpdateAsync(u => u.SetProperty(i => i.RatingRank, 8).SetProperty(i => i.RatingSystem, RatingSystem.Movie).SetProperty(i => i.IsAvailable, true));
            await db.CatalogItems.Where(i => adults.Contains(i.Id))
                    .ExecuteUpdateAsync(u => u.SetProperty(i => i.RatingRank, 17).SetProperty(i => i.RatingSystem, RatingSystem.Movie).SetProperty(i => i.IsAvailable, true));
            var first  = new Keyword { Name = "related probe keyword one" };
            var second = new Keyword { Name = "related probe keyword two" };
            db.Keywords.AddRange(first, second);
            await db.SaveChangesAsync();
            foreach (var movie in adults.Prepend(subject))
                db.ItemKeywords.AddRange(new ItemKeyword { KeywordId = first.Id, CatalogItemId = movie }, new ItemKeyword { KeywordId = second.Id, CatalogItemId = movie });
            foreach (var movie in family) db.ItemKeywords.Add(new ItemKeyword { KeywordId = first.Id, CatalogItemId = movie });
            await db.SaveChangesAsync();
        }

        var kid = await RelatedAsync(data, Kid, subject);
        kid.Should().HaveCount(DetailQuery.RelatedSize, "15 PG titles share a keyword").And.OnlyContain(id => family.Contains(id));
        (await RelatedAsync(data, Adult, subject)).Should().HaveCount(DetailQuery.RelatedSize).And.OnlyContain(id => adults.Contains(id), "two shared keywords score higher");
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static async Task<List<int>> RelatedAsync(BrowseDatabase data, PlayerPrincipal principal, int id)
    {
        await using var db = data.Context();
        var related = await DetailQuery.RelatedAsync(db, principal, id, default);
        related.Should().NotBeNull();
        return related!.Select(r => r.Id).ToList();
    }

    /// <summary> Removes the subject's synthetic genres, keywords and collection, so only the scenario's links count. </summary>
    private static async Task IsolateAsync(MediaServerDbContext db, int subject)
    {
        await db.ItemGenres.Where(g => g.CatalogItemId == subject).ExecuteDeleteAsync();
        await db.ItemKeywords.Where(k => k.CatalogItemId == subject).ExecuteDeleteAsync();
        await db.CatalogItems.Where(i => i.Id == subject).ExecuteUpdateAsync(u => u.SetProperty(i => i.CollectionTmdbId, (int?)null));
    }

    /// <summary> A new genre on every one of <paramref name="ids"/>. </summary>
    private static async Task TagAsync(MediaServerDbContext db, string name, IReadOnlyCollection<int> ids)
    {
        var genre = new Genre { Name = name };
        db.Genres.Add(genre);
        await db.SaveChangesAsync();
        db.ItemGenres.AddRange(ids.Select(id => new ItemGenre { GenreId = genre.Id, CatalogItemId = id }));
        await db.SaveChangesAsync();
    }
}
