using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Identity;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary> Music through the whole pipeline: probe → per-disc-root classification → catalog. </summary>
[Collection("EnvConfigOverrides")]
public sealed class MusicLibraryTests : IDisposable
{
    private readonly LibraryHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static FakeMedia Track(string title, int number, string artist, string album, string? albumArtist = null, int? disc = null,
                                   bool? compilation = null, string? releaseId = null, int year = 2011, double duration = 200)
        => new()
        {
            Duration = duration, Width = null, Height = null,
            Tags = new MusicTrackTags
            {
                Title = title, Track = number, Artists = [artist], Album = album, Disc = disc, Year = year, Compilation = compilation,
                AlbumArtists = albumArtist == null ? [] : [albumArtist], MusicBrainzReleaseId = releaseId,
            },
        };

    [Fact]
    public async Task A_tagged_album_becomes_artist_album_and_tracks()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        _h.Write("Sample Band/First Record (2011)/01 - Opening.flac", Track("Opening", 1, "Sample Band", "First Record"));
        _h.Write("Sample Band/First Record (2011)/02 - Middle.flac", Track("Middle", 2, "Sample Band", "First Record"));
        _h.Write("Sample Band/First Record (2011)/03 - Closing.flac", Track("Closing", 3, "Sample Band", "First Record"));

        var phase1 = await _h.ScanAsync(library);
        phase1.ProbesPending.Should().BeTrue();
        (await _h.ItemsAsync(CatalogItemType.Track)).Should().BeEmpty("music is classified after its folder is probed");
        await _h.Probes.ProbeDueAsync(null, CancellationToken.None);

        var artist = (await _h.ItemsAsync(CatalogItemType.Artist)).Single();
        artist.Title.Should().Be("Sample Band");
        var album = (await _h.ItemsAsync(CatalogItemType.Album)).Single();
        (album.Title, album.ParentId, album.Year, album.MatchState).Should().Be(("First Record", artist.Id, 2011, MatchState.Local));
        var tracks = await _h.ItemsAsync(CatalogItemType.Track);
        tracks.Select(t => (t.Index, t.Title, t.ParentId, t.GrandparentId, t.ArtistName))
              .Should().BeEquivalentTo([(1, "Opening", album.Id, artist.Id, "Sample Band"), (2, "Middle", album.Id, artist.Id, "Sample Band"),
                                        (3, "Closing", album.Id, artist.Id, "Sample Band")]);
        album.LeafCount.Should().Be(3);
        (await _h.ItemAsync(artist.Id)).LeafCount.Should().Be(3);
        await using var db = _h.Db();
        (await db.TrackArtists.CountAsync(t => t.ArtistId == artist.Id)).Should().Be(3);
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_compilation_goes_under_Various_Artists_with_per_track_performers()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        _h.Write("Compilations/Summer Hits/01 - Sun.flac", Track("Sun", 1, "Artist One", "Summer Hits", compilation: true));
        _h.Write("Compilations/Summer Hits/02 - Sea.flac", Track("Sea", 2, "Artist Two", "Summer Hits", compilation: true));
        await _h.ScanAndProbeAsync(library);

        var album = (await _h.ItemsAsync(CatalogItemType.Album)).Single();
        var parent = await _h.ItemAsync(album.ParentId!.Value);
        parent.IdentityKey.Should().Be(IdentityKeys.VariousArtists);
        var tracks = await _h.ItemsAsync(CatalogItemType.Track);
        tracks.Select(t => t.ArtistName).Should().BeEquivalentTo("Artist One", "Artist Two");
        var performers = (await _h.ItemsAsync(CatalogItemType.Artist)).Where(a => a.Id != parent.Id).Select(a => a.Title).ToList();
        performers.Should().BeEquivalentTo("Artist One", "Artist Two");
        await using var db = _h.Db();
        (await db.TrackArtists.CountAsync()).Should().Be(2, "performers are linked for artist pages");
    }

    [Fact]
    public async Task A_multi_disc_album_rolls_disc_folders_into_one_album()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        _h.Write("Long Band/Double Set/Disc 1/01 - Part A.flac", Track("Part A", 1, "Long Band", "Double Set", disc: 1));
        _h.Write("Long Band/Double Set/Disc 1/02 - Part B.flac", Track("Part B", 2, "Long Band", "Double Set", disc: 1));
        _h.Write("Long Band/Double Set/Disc 2/01 - Part C.flac", Track("Part C", 1, "Long Band", "Double Set", disc: 2));
        await _h.ScanAndProbeAsync(library);

        var album = (await _h.ItemsAsync(CatalogItemType.Album)).Single();
        var tracks = await _h.ItemsAsync(CatalogItemType.Track);
        tracks.Should().OnlyContain(t => t.ParentId == album.Id);
        tracks.Select(t => (t.ParentIndex, t.Index)).Should().BeEquivalentTo([(1, 1), (1, 2), (2, 1)]);
        album.LeafCount.Should().Be(3);
    }

    [Fact]
    public async Task A_snacks_reencode_of_a_track_is_a_version_of_the_same_track()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        var media = Track("Only Song", 1, "Solo Artist", "Single Album");
        _h.Write("Solo Artist/Single Album/01 - Only Song.flac", media);
        await _h.ScanAndProbeAsync(library);
        var track = (await _h.ItemsAsync(CatalogItemType.Track)).Single();
        var user = await _h.AddUserAsync("listener-a");
        await _h.SetStateAsync(user, track.Id, playCount: 7);

        _h.Write("Solo Artist/Single Album/01 - Only Song [snacks].m4a", media with { Nonce = "re-encode" }, age: TimeSpan.FromHours(1));
        await _h.ScanAndProbeAsync(library);

        var tracks = await _h.ItemsAsync(CatalogItemType.Track);
        tracks.Should().ContainSingle().Which.Id.Should().Be(track.Id);
        var output = await _h.FileAsync("Solo Artist/Single Album/01 - Only Song [snacks].m4a");
        (await _h.ItemsOfFileAsync(output.Id)).Should().Equal(track.Id);
        await using var db = _h.Db();
        (await db.CatalogItemFiles.CountAsync(l => l.CatalogItemId == track.Id)).Should().Be(2);
        (await db.UserItemStates.SingleAsync()).PlayCount.Should().Be(7);
    }

    [Fact]
    public async Task Retagging_moves_files_between_tracks_and_tagging_an_album_rekeys_it_in_place()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        _h.Write("Pair Band/Pair Album/01.flac", Track("Song One", 1, "Pair Band", "Pair Album"));
        _h.Write("Pair Band/Pair Album/01.m4a", Track("Song Two", 2, "Pair Band", "Pair Album"));   // same basename, different track
        await _h.ScanAndProbeAsync(library);
        var album = (await _h.ItemsAsync(CatalogItemType.Album)).Single();
        album.IdentityKey.Should().NotStartWith("album:mb:");
        var one = (await _h.ItemsAsync(CatalogItemType.Track)).Single(t => t.Index == 1);
        var two = (await _h.ItemsAsync(CatalogItemType.Track)).Single(t => t.Index == 2);
        var flac = await _h.FileAsync("Pair Band/Pair Album/01.flac");
        var m4a = await _h.FileAsync("Pair Band/Pair Album/01.m4a");
        var user = await _h.AddUserAsync("listener-b");
        await _h.SetStateAsync(user, one.Id, playCount: 4, lastFileId: flac.Id);
        await _h.SetStateAsync(user, two.Id, playCount: 1, lastFileId: m4a.Id);

        // Swap the two files' contents (and tag the album with a MusicBrainz release id while at it).
        const string release = "0b6a9cf0-2b07-4f3a-9a2e-1b5d2d1f5c11";
        _h.Write("Pair Band/Pair Album/01.flac", Track("Song Two", 2, "Pair Band", "Pair Album", releaseId: release));
        _h.Write("Pair Band/Pair Album/01.m4a", Track("Song One", 1, "Pair Band", "Pair Album", releaseId: release));
        await _h.ScanAndProbeAsync(library);

        (await _h.ItemsOfFileAsync(flac.Id)).Should().Equal([two.Id], "files follow their tags");
        (await _h.ItemsOfFileAsync(m4a.Id)).Should().Equal(one.Id);
        var rekeyed = (await _h.ItemsAsync(CatalogItemType.Album)).Single();
        rekeyed.Id.Should().Be(album.Id, "the album is re-keyed in place, not duplicated");
        rekeyed.IdentityKey.Should().Be(IdentityKeys.AlbumMusicBrainz(release));
        await using var db = _h.Db();
        var states = await db.UserItemStates.AsNoTracking().OrderBy(s => s.CatalogItemId).ToListAsync();
        states.Select(s => (s.CatalogItemId, s.PlayCount)).Should().BeEquivalentTo([(one.Id, 4), (two.Id, 1)], "state stays on the titles");
        states.Should().OnlyContain(s => s.LastFileId == null, "a file that left an item is no longer its last-played version");
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_new_album_artist_on_a_MusicBrainz_album_reparents_it_in_place()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        const string release = "6f1c4c2e-6c40-4c1f-9c55-2f2f7f6d1a01";
        _h.Write("Moving/Album/01 - A.flac", Track("A", 1, "First Name", "Moving Album", albumArtist: "First Name", releaseId: release));
        await _h.ScanAndProbeAsync(library);
        var album = (await _h.ItemsAsync(CatalogItemType.Album)).Single();
        var track = (await _h.ItemsAsync(CatalogItemType.Track)).Single();

        _h.Write("Moving/Album/01 - A.flac", Track("A", 1, "Second Name", "Moving Album", albumArtist: "Second Name", releaseId: release));
        await _h.ScanAndProbeAsync(library);

        var moved = await _h.ItemAsync(album.Id);
        var newArtist = await _h.ItemAsync(moved.ParentId!.Value);
        newArtist.Title.Should().Be("Second Name");
        (await _h.ItemAsync(track.Id)).GrandparentId.Should().Be(newArtist.Id);
        (await _h.RecomputeAllAsync()).Should().Be(0);
        await _h.ScanAsync(library);   // purge drops the now-empty first artist
        (await _h.ItemsAsync(CatalogItemType.Artist)).Select(a => a.Title).Should().Equal("Second Name");
    }

    [Fact]
    public async Task A_failed_probe_keeps_previous_data_and_backs_off()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        var path = _h.Write("Retry Band/Retry Album/01 - Retry.flac", Track("Retry", 1, "Retry Band", "Retry Album"));
        await _h.ScanAndProbeAsync(library);
        var before = await _h.FileAsync("Retry Band/Retry Album/01 - Retry.flac");
        var track = (await _h.ItemsOfFileAsync(before.Id)).Single();

        _h.Write("Retry Band/Retry Album/01 - Retry.flac", Track("Retry", 1, "Retry Band", "Retry Album", duration: 333));
        _h.Probe.Failures[path] = "probe timed out after 120 s";
        await _h.ScanAndProbeAsync(library);

        var after = await _h.FileAsync("Retry Band/Retry Album/01 - Retry.flac");
        after.Id.Should().Be(before.Id);
        after.DurationSeconds.Should().Be(before.DurationSeconds, "previous facts are kept");
        after.MusicTagsJson.Should().Be(before.MusicTagsJson);
        after.ProbeError.Should().Contain("timed out");
        after.ProbeAttempts.Should().Be(1);
        after.NextProbeAt.Should().BeAfter(DateTime.UtcNow.AddMinutes(4));
        (await _h.ItemsOfFileAsync(after.Id)).Should().Equal([track], "a failed probe never unbinds or removes a file");

        _h.Probe.Failures.Clear();
        _h.Time.Offset = TimeSpan.FromMinutes(6);
        await _h.Probes.ProbeDueAsync(null, CancellationToken.None);
        var retried = await _h.FileAsync("Retry Band/Retry Album/01 - Retry.flac");
        (retried.DurationSeconds, retried.ProbeAttempts, retried.ProbeError, retried.NextProbeAt).Should().Be((333.0, 0, (string?)null, (DateTime?)null));
    }
}
