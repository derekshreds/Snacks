using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     Library access applies to files, not only to items: one title kept in an allowed and in an
///     excluded library is one item with one version per file, and a library-restricted profile is never listed, streamed
///     or credited a file from the excluded library — while an unrestricted profile sees every version.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class VersionLibraryAccessTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("snacks-versions-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch { /* best effort */ }
    }

    /// <summary> Adds a second version of <paramref name="itemId"/> (a copy of its default file) that lives only in <paramref name="libraryId"/>. </summary>
    private static async Task<int> AddVersionInAsync(BrowseHarness h, int itemId, int libraryId, string? path = null, long? size = null)
    {
        await using var db = h.Db();
        var source = await db.LibraryFiles.AsNoTracking().FirstAsync(f => f.Id == h.Catalog.FileOf[itemId]);
        source.Id      = 0;
        source.Path    = path ?? source.Path + ".kids-cut";
        source.PathKey = source.Path.ToLowerInvariant();
        if (size != null) source.Size = size.Value;
        db.LibraryFiles.Add(source);
        await db.SaveChangesAsync();
        db.LibraryFileMembers.Add(new LibraryFileMember { LibraryId = libraryId, LibraryFileId = source.Id });
        db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = itemId, LibraryFileId = source.Id });
        if (!await db.CatalogItemLibraries.AnyAsync(l => l.CatalogItemId == itemId && l.LibraryId == libraryId))
            db.CatalogItemLibraries.Add(new CatalogItemLibrary { CatalogItemId = itemId, LibraryId = libraryId });
        await db.SaveChangesAsync();
        return source.Id;
    }

    [Fact]
    public async Task A_library_restricted_profile_lists_and_resolves_only_versions_in_its_libraries()
    {
        await using var h = await BrowseHarness.StartAsync();
        var movie = h.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.Libraries.Length == 1).Id;
        var main  = h.Catalog.FileOf[movie];
        var kids  = await AddVersionInAsync(h, movie, h.Catalog.KidsLibraryId);

        var restricted = await h.JsonAsync(h.Library, $"items/{movie}");
        restricted["versions"]!.AsArray().Select(v => v!["id"]!.GetValue<int>()).Should().Equal([kids], "the Main-only file is not the profile's to see");

        var adult = await h.JsonAsync(h.Adult, $"items/{movie}");
        adult["versions"]!.AsArray().Select(v => v!["id"]!.GetValue<int>()).Should().Equal([main, kids], "an unrestricted profile sees both, default first");

        // The seam a client versionId is resolved through.
        var library = TestPolicies.Principal(h.Library.UserId, TestPolicies.KidsLibrary(h.Catalog.KidsLibraryId));
        var everyone = TestPolicies.Principal(h.Adult.UserId, TestPolicies.Adult);
        await using var db = h.Db();
        (await PlayerPolicy.VersionsOf(db, library, movie).Where(f => f.Id == main).AnyAsync()).Should().BeFalse();
        (await PlayerPolicy.VersionsOf(db, library, movie).Where(f => f.Id == kids).AnyAsync()).Should().BeTrue();
        (await PlayerPolicy.VersionsOf(db, everyone, movie).Select(f => f.Id).ToListAsync()).Should().BeEquivalentTo([main, kids]);
    }

    [Fact]
    public async Task An_episode_added_to_an_excluded_library_does_not_move_a_show_up_for_a_library_restricted_profile()
    {
        await using var h = await BrowseHarness.StartAsync();
        var c    = h.Catalog;
        var show = c.OfType(CatalogItemType.Show).First(s => s.Libraries.Contains(c.KidsLibraryId)).Id;   // the oldest Kids show
        var late = c.OfType(CatalogItemType.Episode).Last(e => e.GrandparentId == show).Id;
        var when = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await using (var db = h.Db())
        {
            // A new episode lands in the main library only: it is the show's newest leaf, outside the Kids library.
            await db.CatalogItemLibraries.Where(m => m.CatalogItemId == late && m.LibraryId == c.KidsLibraryId).ExecuteDeleteAsync();
            await db.LibraryFileMembers.Where(m => m.LibraryFileId == c.FileOf[late] && m.LibraryId == c.KidsLibraryId).ExecuteDeleteAsync();
            await db.CatalogItems.Where(i => i.Id == late).ExecuteUpdateAsync(u => u.SetProperty(i => i.AddedAt, when));
            await db.CatalogItems.Where(i => i.Id == show).ExecuteUpdateAsync(u => u.SetProperty(i => i.LastLeafAddedAt, when));
        }

        static int First(System.Text.Json.Nodes.JsonObject page) => page["items"]![0]!["id"]!.GetValue<int>();
        First(await h.JsonAsync(h.Adult, "items?type=show&sort=episodeAdded&order=desc&take=5")).Should().Be(show, "everyone else sees the new episode");
        First(await h.JsonAsync(h.Library, "items?type=show&sort=episodeAdded&order=desc&take=5")).Should().NotBe(show, "nothing new in the Kids library");

        static int? RowFirst(System.Text.Json.Nodes.JsonObject home)
            => home["rows"]!.AsArray().FirstOrDefault(r => r!["id"]!.GetValue<string>() == "recent-shows")?["items"]![0]!["id"]!.GetValue<int>();
        RowFirst(await h.JsonAsync(h.Adult, "home")).Should().Be(show);
        RowFirst(await h.JsonAsync(h.Library, "home")).Should().NotBe(show);
    }

    [Fact]
    public async Task A_track_streams_and_counts_the_permitted_file_for_a_library_restricted_profile()
    {
        await using var h = await BrowseHarness.StartAsync();
        var track = h.Catalog.OfType(CatalogItemType.Track).First().Id;
        var music = h.Catalog.FileOf[track];

        var explicitBytes = Enumerable.Range(0, 4_000).Select(i => (byte)(i % 13)).ToArray();
        var cleanBytes    = Enumerable.Range(0, 3_000).Select(i => (byte)(200 - i % 7)).ToArray();
        var explicitPath  = Path.Combine(_folder, "01 Synthetic Song (Explicit).flac");
        var cleanPath     = Path.Combine(_folder, "01 Synthetic Song (Clean).flac");
        await File.WriteAllBytesAsync(explicitPath, explicitBytes);
        await File.WriteAllBytesAsync(cleanPath, cleanBytes);
        await using (var db = h.Db())
            await db.LibraryFiles.Where(f => f.Id == music).ExecuteUpdateAsync(s => s.SetProperty(f => f.Path, explicitPath).SetProperty(f => f.Size, explicitBytes.Length));
        var clean = await AddVersionInAsync(h, track, h.Catalog.KidsLibraryId, cleanPath, cleanBytes.Length);

        using var client = new HttpClient { BaseAddress = h.Accounts.Host.Client.BaseAddress };
        async Task<byte[]> StreamAsync(BrowseHarness.Profile profile)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/media/v1/items/{track}/stream");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.AccessToken);
            using var response = await client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            return await response.Content.ReadAsByteArrayAsync();
        }

        (await StreamAsync(h.Library)).Should().Equal(cleanBytes, "the default (explicit) file sits in a library the profile may not use");
        (await StreamAsync(h.Adult)).Should().Equal(explicitBytes, "an unrestricted profile gets the default version");

        await h.MutateAsync(h.Library, HttpMethod.Post, $"items/{track}/played", new { secondsPlayed = 600 });
        await h.MutateAsync(h.Adult, HttpMethod.Post, $"items/{track}/played", new { secondsPlayed = 600 });
        await using var check = h.Db();
        (await check.PlaybackHistory.Where(r => r.PlayerUserId == h.Library.UserId).Select(r => r.LibraryFileId).SingleAsync()).Should().Be(clean);
        (await check.PlaybackHistory.Where(r => r.PlayerUserId == h.Adult.UserId).Select(r => r.LibraryFileId).SingleAsync()).Should().Be(music);
        (await check.UserItemStates.Where(s => s.PlayerUserId == h.Library.UserId && s.CatalogItemId == track).Select(s => s.LastFileId).SingleAsync()).Should().Be(clean);
    }
}
