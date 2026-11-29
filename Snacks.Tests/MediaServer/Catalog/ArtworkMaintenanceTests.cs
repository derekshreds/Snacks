using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Data;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     The artwork housekeeping pass as the module composes it (real <c>mediaserver.db</c>, metadata path under the work
///     directory): the keep-list covers every key column (<c>CatalogItem</c> poster/backdrop/logo/thumb and
///     <c>Person.ProfileKey</c>), only old unreferenced originals go, and people, genres and keywords nothing links to any
///     more are removed first — so an orphaned person's profile picture is collected too.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class ArtworkMaintenanceTests
{
    [Fact]
    public async Task A_pass_keeps_every_referenced_key_and_removes_old_unreferenced_originals()
    {
        using var context = new MediaServerTestContext();
        await context.SetEnabledAsync(true);
        var store = context.Services.GetRequiredService<ArtworkStore>();
        var images = new Dictionary<string, string>();
        foreach (var (name, color) in new[] { ("poster", SKColors.Red), ("backdrop", SKColors.Green), ("logo", SKColors.Blue),
                                              ("thumb", SKColors.Orange), ("profile", SKColors.Purple), ("orphan", SKColors.Yellow),
                                              ("formerCast", SKColors.Cyan) })
            images[name] = (await store.IngestFromBytesAsync(TestImages.Solid(120, 80, color), CancellationToken.None)).Key;
        store.RootDirectory.Should().Be(Path.Combine(context.DefaultMetadataPath, "artwork"));

        var factory = context.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>();
        int formerCastId, formerGenreId, formerKeywordId, castId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var now = DateTime.UtcNow;
            var film = new CatalogItem
            {
                Type = CatalogItemType.Movie, Title = "Synthetic Film", SortTitle = "synthetic film", NormalizedTitle = "synthetic film",
                PosterKey = images["poster"], BackdropKey = images["backdrop"], LogoKey = images["logo"], MatchState = MatchState.Local,
                AddedAt = now, UpdatedAt = now,
            };
            db.CatalogItems.Add(film);
            db.CatalogItems.Add(new CatalogItem
            {
                Type = CatalogItemType.Album, Title = "Synthetic Album", SortTitle = "synthetic album", NormalizedTitle = "synthetic album",
                PosterKey = images["thumb"], ThumbKey = images["thumb"], MatchState = MatchState.Local, AddedAt = now, UpdatedAt = now,
            });
            var cast = new Person { TmdbId = 900_001, Name = "Test Person", ProfileKey = images["profile"] };
            // Credits replaced on a refresh (or the title purged): nothing links to these any more.
            var formerCast = new Person { TmdbId = 900_002, Name = "Former Cast", ProfileKey = images["formerCast"] };
            var genre = new Genre { Name = "Drama" };
            var formerGenre = new Genre { Name = "Sport" };
            var keyword = new Keyword { TmdbId = 4001, Name = "lighthouse" };
            var formerKeyword = new Keyword { TmdbId = 4002, Name = "storm" };
            db.AddRange(cast, formerCast, genre, formerGenre, keyword, formerKeyword);
            await db.SaveChangesAsync();
            db.Credits.Add(new Credit { CatalogItemId = film.Id, PersonId = cast.Id, Kind = CreditKind.Cast, Character = "Lead", Order = 0 });
            db.ItemGenres.Add(new ItemGenre { CatalogItemId = film.Id, GenreId = genre.Id });
            db.ItemKeywords.Add(new ItemKeyword { CatalogItemId = film.Id, KeywordId = keyword.Id });
            await db.SaveChangesAsync();
            (castId, formerCastId, formerGenreId, formerKeywordId) = (cast.Id, formerCast.Id, formerGenre.Id, formerKeyword.Id);

            (await ArtworkReferences.LoadAsync(db, CancellationToken.None))
                .Should().BeEquivalentTo(images.Where(i => i.Key != "orphan").Select(i => i.Value));
        }
        foreach (var key in images.Values)
            File.SetLastWriteTimeUtc(ArtworkStore.OriginalPath(store.RootDirectory, key), DateTime.UtcNow.AddDays(-3));

        // Built the way the host builds it (resolving every IHostedService would need the transcoder's SignalR hub).
        var worker = ActivatorUtilities.CreateInstance<ArtworkMaintenanceWorker>(context.Services);
        await worker.RunOnceAsync(CancellationToken.None);

        store.GetInfo(images["orphan"]).Should().BeNull();
        store.GetInfo(images["formerCast"]).Should().BeNull("a person without credits is removed, and with it the last reference to its picture");
        foreach (var (name, key) in images.Where(i => i.Key is not ("orphan" or "formerCast")))
            store.GetInfo(key).Should().NotBeNull($"the {name} is referenced");
        await using (var db = await factory.CreateDbContextAsync())
        {
            (await db.People.Select(p => p.Id).ToListAsync()).Should().Equal(castId);
            (await db.Genres.AnyAsync(g => g.Id == formerGenreId)).Should().BeFalse("a genre no title uses is removed");
            (await db.Keywords.AnyAsync(k => k.Id == formerKeywordId)).Should().BeFalse("a keyword no title uses is removed");
            (await db.Genres.CountAsync()).Should().Be(1);
            (await db.Keywords.CountAsync()).Should().Be(1);
        }
        _ = formerCastId;
    }
}
