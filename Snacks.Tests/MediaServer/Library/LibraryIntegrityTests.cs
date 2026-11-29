using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.FileEvents;
using Snacks.MediaServer.Library.Identity;
using Snacks.MediaServer.Library.Scanning;
using Xunit;
using LibraryEntity = Snacks.MediaServer.Data.Library;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/******************************************************************
 *  Library data integrity.
 *  Each test pins one integrity rule; names are synthetic.
 ******************************************************************/

/// <summary> Shared fixture helpers for the integrity tests. </summary>
internal static class IntegrityFixtures
{
    /// <summary> A music file's tags (no MusicBrainz ids unless given). </summary>
    public static FakeMedia Tagged(string? title, int? number, string artist = "Pair Band", string album = "Pair Album",
                                   string? recording = null, string? release = null, string? artistId = null,
                                   string? albumArtist = null, string? albumArtistId = null)
        => new()
        {
            Duration = 200, Width = null, Height = null,
            Tags = new MusicTrackTags
            {
                Title = title, Track = number, Artists = [artist], Album = album, Year = 2011,
                MusicBrainzRecordingId = recording, MusicBrainzReleaseId = release,
                MusicBrainzArtistIds = artistId == null ? [] : [artistId],
                AlbumArtists = albumArtist == null ? [] : [albumArtist],
                MusicBrainzAlbumArtistIds = albumArtistId == null ? [] : [albumArtistId],
            },
        };

    /// <summary> Unlocked tracks that hold user state or history but no file at all (invisible to players, never purged). </summary>
    public static async Task<int> StrandedTracksAsync(LibraryHarness h)
    {
        await using var db = h.Db();
        return await db.CatalogItems.CountAsync(i => i.Type == CatalogItemType.Track && !i.MatchLocked
                                                     && !db.CatalogItemFiles.Any(l => l.CatalogItemId == i.Id)
                                                     && (db.UserItemStates.Any(s => s.CatalogItemId == i.Id)
                                                         || db.PlaybackHistory.Any(p => p.CatalogItemId == i.Id)));
    }

    public static async Task AddHistoryAsync(LibraryHarness h, int userId, int itemId, int? fileId)
    {
        await using var db = h.Db();
        db.PlaybackHistory.Add(new PlaybackHistory
        {
            PlayerUserId = userId, CatalogItemId = itemId, TitleSnapshot = "snapshot", LibraryFileId = fileId,
            StartedAt = DateTime.UtcNow.AddDays(-1), PlayMethod = PlayMethod.DirectPlay,
        });
        await db.SaveChangesAsync();
    }

    public static async Task SetFoldersAsync(LibraryHarness h, int libraryId, params string[] relativeFolders)
    {
        await using var db = h.Db();
        var row = await db.Libraries.SingleAsync(l => l.Id == libraryId);
        row.FoldersJson = LibraryFolders.Serialize(relativeFolders.Select(h.PathOf));
        await db.SaveChangesAsync();
    }

    /// <summary> Copies a file byte for byte (a share copied elsewhere), with an mtime past the stability window. </summary>
    public static void CopyFile(LibraryHarness h, string fromRelative, string toRelative)
    {
        var target = h.PathOf(toRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(h.PathOf(fromRelative), target);
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddHours(-1));
    }

    /// <summary> Every file row as "id path [libraries]", in id order (a snapshot to compare across scans). </summary>
    public static async Task<string> FileSnapshotAsync(LibraryHarness h)
    {
        await using var db = h.Db();
        var members = (await db.LibraryFileMembers.AsNoTracking().ToListAsync())
                      .ToLookup(m => m.LibraryFileId, m => m.LibraryId);
        var files = await db.LibraryFiles.AsNoTracking().OrderBy(f => f.Id).Select(f => new { f.Id, f.Path }).ToListAsync();
        return string.Join("\n", files.Select(f => $"{f.Id} {f.Path} [{string.Join(",", members[f.Id].Order())}]"));
    }

    public static async Task<LibraryEntity> LibraryRowAsync(LibraryHarness h, int libraryId)
    {
        await using var db = h.Db();
        return await db.Libraries.AsNoTracking().SingleAsync(l => l.Id == libraryId);
    }

    public static MediaFileEvent Event(MediaFileEventKind kind, string path, string? other = null) => new(kind, path, other, DateTime.UtcNow);
}

/******************************************************************
 *  Music: re-tags, re-encodes, durable classification
 ******************************************************************/

/// <summary> Music re-tags never strand user state; a tag-stripped re-encode never duplicates an artist; classification is durable. </summary>
[Collection("EnvConfigOverrides")]
public sealed class MusicIntegrityTests : IDisposable
{
    private const string ArtistMb  = "a1a1a1a1-1111-4111-8111-000000000001";
    private const string ReleaseMb = "b2b2b2b2-2222-4222-8222-000000000002";

    private readonly LibraryHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static FakeMedia Tagged(string? title, int? number, string artist = "Pair Band", string album = "Pair Album", string? recording = null,
                                    string? release = null, string? artistId = null, string? albumArtist = null, string? albumArtistId = null)
        => IntegrityFixtures.Tagged(title, number, artist, album, recording, release, artistId, albumArtist, albumArtistId);

    [Fact]
    public async Task Retitling_an_untagged_track_keeps_its_id_and_every_play_on_the_visible_track()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        _h.Write("Pair Band/Pair Album/01 - Opener.flac", Tagged("Opener", 1));
        _h.Write("Pair Band/Pair Album/03 - Sogn.flac", Tagged(null, null));   // no title or number tag: both from the file name
        await _h.ScanAndProbeAsync(library);
        var sogn = (await _h.ItemsAsync(CatalogItemType.Track)).Single(t => t.Index == 3);
        sogn.Title.Should().Be("Sogn");
        var file = await _h.FileAsync("Pair Band/Pair Album/03 - Sogn.flac");
        var user = await _h.AddUserAsync("listener-r");
        await _h.SetStateAsync(user, sogn.Id, playCount: 12, completed: true, lastFileId: file.Id, inMyList: true);
        await IntegrityFixtures.AddHistoryAsync(_h, user, sogn.Id, file.Id);

        _h.Write("Pair Band/Pair Album/03 - Sogn.flac", Tagged("Song", 3));   // the title typo is fixed in the tags
        await _h.ScanAndProbeAsync(library);

        var tracks = await _h.ItemsAsync(CatalogItemType.Track);
        tracks.Should().HaveCount(2);
        var song = tracks.Single(t => t.Index == 3);
        (song.Id, song.Title, song.IsAvailable).Should().Be((sogn.Id, "Song", true), "the track is re-identified in place");
        (await _h.ItemsOfFileAsync(file.Id)).Should().Equal(song.Id);
        await using var db = _h.Db();
        var state = await db.UserItemStates.AsNoTracking().SingleAsync();
        (state.CatalogItemId, state.PlayCount, state.Completed, state.InMyList, state.LastFileId).Should().Be((song.Id, 12, true, true, (int?)file.Id));
        (await db.PlaybackHistory.AsNoTracking().SingleAsync()).CatalogItemId.Should().Be(song.Id);
        (await IntegrityFixtures.StrandedTracksAsync(_h)).Should().Be(0, "no play count, completion or history is left on an invisible track");
        (await db.LibraryFiles.CountAsync(f => f.MusicClassifyDueAt != null)).Should().Be(0);
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_retag_onto_an_existing_track_merges_the_emptied_track_and_its_state_into_it()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        _h.Write("Pair Band/Pair Album/03 - Song.flac", Tagged("Song", 3));
        _h.Write("Pair Band/Pair Album/03 - Sogn.mp3", Tagged(null, null));   // an older rip, titled from its file name
        await _h.ScanAndProbeAsync(library);
        var tracks = await _h.ItemsAsync(CatalogItemType.Track);
        var song = tracks.Single(t => t.Title == "Song");
        var sogn = tracks.Single(t => t.Title == "Sogn");
        var mp3 = await _h.FileAsync("Pair Band/Pair Album/03 - Sogn.mp3");
        var a = await _h.AddUserAsync("listener-a");
        var b = await _h.AddUserAsync("listener-b");
        await _h.SetStateAsync(a, song.Id, playCount: 2, lastPlayed: DateTime.UtcNow.AddDays(-3));
        await _h.SetStateAsync(a, sogn.Id, playCount: 5, lastPlayed: DateTime.UtcNow.AddDays(-1), lastFileId: mp3.Id);
        await _h.SetStateAsync(b, sogn.Id, playCount: 1, lastFileId: mp3.Id);
        await IntegrityFixtures.AddHistoryAsync(_h, b, sogn.Id, mp3.Id);

        _h.Write("Pair Band/Pair Album/03 - Sogn.mp3", Tagged("Song", 3));
        await _h.ScanAndProbeAsync(library);

        (await _h.ItemsAsync(CatalogItemType.Track)).Should().ContainSingle().Which.Id.Should().Be(song.Id);
        (await _h.ItemsOfFileAsync(mp3.Id)).Should().Equal(song.Id);
        (await _h.Identity.ResolveAliasAsync(sogn.Id)).Should().Be(song.Id, "the emptied track was merged, not left behind");
        await using var db = _h.Db();
        var states = await db.UserItemStates.AsNoTracking().OrderBy(s => s.PlayerUserId).ToListAsync();
        states.Select(s => (s.PlayerUserId, s.CatalogItemId, s.PlayCount)).Should().Equal((a, song.Id, 7), (b, song.Id, 1));
        states.Single(s => s.PlayerUserId == a).LastFileId.Should().Be(mp3.Id, "the later play's file is still a version of the merged track");
        (await db.PlaybackHistory.AsNoTracking().SingleAsync()).CatalogItemId.Should().Be(song.Id);
        (await IntegrityFixtures.StrandedTracksAsync(_h)).Should().Be(0);
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_new_recording_id_at_the_same_position_reuses_the_track_instead_of_failing()
    {
        const string first = "11111111-1111-4111-8111-111111111111";
        const string second = "22222222-2222-4222-8222-222222222222";
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        _h.Write("Merge Band/Merge Album/01 - Same.flac", Tagged("Same", 1, "Merge Band", "Merge Album", recording: first));
        await _h.ScanAndProbeAsync(library);
        var track = (await _h.ItemsAsync(CatalogItemType.Track)).Single();
        track.MusicBrainzId.Should().Be(first);
        var user = await _h.AddUserAsync("listener-m");
        await _h.SetStateAsync(user, track.Id, playCount: 3);

        // MusicBrainz merged the recording: a Picard re-tag changes only its id.
        _h.Write("Merge Band/Merge Album/01 - Same.flac", Tagged("Same", 1, "Merge Band", "Merge Album", recording: second));
        await _h.ScanAndProbeAsync(library);
        var retagged = (await _h.ItemsAsync(CatalogItemType.Track)).Should().ContainSingle().Subject;
        (retagged.Id, retagged.MusicBrainzId).Should().Be((track.Id, second));

        // A second version of the same position tagged with yet another recording id joins the same track.
        _h.Write("Merge Band/Merge Album/01 - Same [snacks].m4a", Tagged("Same", 1, "Merge Band", "Merge Album", recording: "33333333-3333-4333-8333-333333333333"));
        await _h.ScanAndProbeAsync(library);
        (await _h.ItemsAsync(CatalogItemType.Track)).Should().ContainSingle().Which.Id.Should().Be(track.Id);
        await using var db = _h.Db();
        (await db.CatalogItemFiles.CountAsync(l => l.CatalogItemId == track.Id)).Should().Be(2);
        (await db.LibraryFiles.CountAsync(f => f.MusicClassifyDueAt != null)).Should().Be(0, "every classification succeeded (none was deferred after a failure)");
        (await db.UserItemStates.AsNoTracking().SingleAsync()).PlayCount.Should().Be(3);
    }

    [Fact]
    public async Task A_classification_cut_off_after_the_probe_commit_is_completed_by_the_next_probe_run()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        _h.Write("Late Band/Late Album/01 - A.flac", Tagged("A", 1, "Late Band", "Late Album"));
        _h.Write("Late Band/Late Album/02 - B.flac", Tagged("B", 2, "Late Band", "Late Album"));
        await _h.ScanAsync(library);

        // The module is disabled (or the app stops) right after the probe results are committed.
        var notifier = _h.Services.GetRequiredService<LibraryChangeNotifier>();
        using var stop = new CancellationTokenSource();
        void Cancel(LibraryChange _) => stop.Cancel();
        notifier.Changed += Cancel;
        var interrupted = () => _h.Probes.ProbeDueAsync(null, stop.Token);
        await interrupted.Should().ThrowAsync<OperationCanceledException>();
        notifier.Changed -= Cancel;

        (await _h.ItemsAsync(CatalogItemType.Track)).Should().BeEmpty();
        await using (var db = _h.Db())
            (await db.LibraryFiles.AsNoTracking().ToListAsync()).Should().OnlyContain(f => f.NextProbeAt == null && f.MusicClassifyDueAt != null,
                "probed, and still owed a classification");

        // Nothing is due for probing any more and no scan sees a change; the next run classifies the folder anyway.
        await _h.Probes.ProbeDueAsync(null, CancellationToken.None);
        (await _h.ItemsAsync(CatalogItemType.Track)).Select(t => t.Title).Should().BeEquivalentTo("A", "B");
        await using var check = _h.Db();
        (await check.LibraryFiles.CountAsync(f => f.MusicClassifyDueAt != null)).Should().Be(0);
    }

    [Fact]
    public async Task One_failing_music_folder_never_blocks_the_others_and_is_retried_later()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        _h.Write("Bad Band/Bad Album/01 - Poison.flac", Tagged("Poison", 1, "Bad Band", "Bad Album"));
        _h.Write("Good Band/Good Album/01 - Fine.flac", Tagged("Fine", 1, "Good Band", "Good Album"));
        await _h.ScanAsync(library);
        await using (var db = _h.Db())
            await db.Database.ExecuteSqlRawAsync(
                """CREATE TRIGGER "test_poison" BEFORE INSERT ON "CatalogItems" WHEN NEW."Title" = 'Poison' BEGIN SELECT RAISE(ABORT, 'injected failure'); END;""");

        var run = () => _h.Probes.ProbeDueAsync(null, CancellationToken.None);
        await run.Should().NotThrowAsync("a failing folder is logged and deferred");

        (await _h.ItemsAsync(CatalogItemType.Track)).Select(t => t.Title).Should().Equal("Fine");
        (await _h.FileAsync("Good Band/Good Album/01 - Fine.flac")).MusicClassifyDueAt.Should().BeNull();
        (await _h.FileAsync("Bad Band/Bad Album/01 - Poison.flac")).MusicClassifyDueAt
            .Should().BeAfter(DateTime.UtcNow.AddMinutes(10), "retried after the retry delay, not in a hot loop");

        await using (var db = _h.Db())
            await db.Database.ExecuteSqlRawAsync("""DROP TRIGGER "test_poison";""");
        _h.Time.Offset = TimeSpan.FromMinutes(16);
        await _h.Probes.ProbeDueAsync(null, CancellationToken.None);
        (await _h.ItemsAsync(CatalogItemType.Track)).Select(t => t.Title).Should().BeEquivalentTo("Fine", "Poison");
        (await _h.FileAsync("Bad Band/Bad Album/01 - Poison.flac")).MusicClassifyDueAt.Should().BeNull();
    }

    [Fact]
    public async Task A_tag_stripped_reencode_kept_beside_its_source_is_one_track_with_one_artist_and_one_performer_link()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        _h.Write("Echo Band/Echo Album/01 - Wave.flac",
                 Tagged("Wave", 1, "Echo Band", "Echo Album", "c3c3c3c3-3333-4333-8333-000000000003", ReleaseMb, ArtistMb, "Echo Band", ArtistMb));
        await _h.ScanAndProbeAsync(library);
        var artist = (await _h.ItemsAsync(CatalogItemType.Artist)).Single();
        artist.IdentityKey.Should().Be(IdentityKeys.ArtistMusicBrainz(ArtistMb));
        var track = (await _h.ItemsAsync(CatalogItemType.Track)).Single();

        // The transcoder's default m4a output keeps title/artist/album tags but drops every MUSICBRAINZ_* tag.
        for (var pass = 0; pass < 2; pass++)
        {
            _h.Write("Echo Band/Echo Album/01 - Wave [snacks].m4a", Tagged("Wave", 1, "Echo Band", "Echo Album", albumArtist: "Echo Band"));
            await _h.ScanAndProbeAsync(library);

            (await _h.ItemsAsync(CatalogItemType.Artist)).Select(a => a.Id).Should().Equal([artist.Id], "no duplicate name-keyed artist (pass {0})", pass);
            (await _h.ItemsAsync(CatalogItemType.Track)).Select(t => t.Id).Should().Equal([track.Id], "both files are versions of one track");
            await using var db = _h.Db();
            (await db.TrackArtists.AsNoTracking().Select(t => new { t.TrackId, t.ArtistId }).ToListAsync())
                .Should().ContainSingle().Which.Should().Be(new { TrackId = track.Id, ArtistId = artist.Id }, "the performer link never flaps");
            (await db.CatalogItemFiles.CountAsync(l => l.CatalogItemId == track.Id)).Should().Be(2);
        }
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Replacing_an_album_with_tag_stripped_reencodes_keeps_it_and_its_artist_in_place()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Music);
        static string Flac(int n) => $"Echo Band/Echo Album/0{n} - Wave {n}.flac";
        for (var n = 1; n <= 2; n++)
            _h.Write(Flac(n), Tagged($"Wave {n}", n, "Echo Band", "Echo Album", $"c3c3c3c3-3333-4333-8333-00000000000{n}", ReleaseMb, ArtistMb, "Echo Band", ArtistMb));
        _h.Write("Echo Band/Second Album/01 - Tide.flac",
                 Tagged("Tide", 1, "Echo Band", "Second Album", "c3c3c3c3-3333-4333-8333-000000000009", "b2b2b2b2-2222-4222-8222-000000000009",
                        ArtistMb, "Echo Band", ArtistMb));
        await _h.ScanAndProbeAsync(library);
        var artist = (await _h.ItemsAsync(CatalogItemType.Artist)).Single();
        var album = (await _h.ItemsAsync(CatalogItemType.Album)).Single(a => a.Title == "Echo Album");

        // Replace-original: each FLAC becomes an m4a without MusicBrainz tags (FileReplaced keeps the file id).
        for (var n = 1; n <= 2; n++)
        {
            var flac = _h.PathOf(Flac(n));
            File.Delete(flac);
            var m4a = _h.Write($"Echo Band/Echo Album/0{n} - Wave {n}.m4a", Tagged($"Wave {n}", n, "Echo Band", "Echo Album", albumArtist: "Echo Band"));
            await _h.Events.HandleAsync(IntegrityFixtures.Event(MediaFileEventKind.Replaced, flac, m4a), CancellationToken.None);
            await _h.Probes.ProbeDueAsync(null, CancellationToken.None);

            (await _h.ItemsAsync(CatalogItemType.Artist)).Select(a => a.Id).Should().Equal([artist.Id], "no duplicate artist after replacing track {0}", n);
            await using var db = _h.Db();
            (await db.TrackArtists.AsNoTracking().Select(t => t.ArtistId).Distinct().ToListAsync()).Should().Equal(artist.Id);
        }

        var after = await _h.ItemAsync(album.Id);
        after.ParentId.Should().Be(artist.Id, "the album stays under its artist");
        after.IdentityKey.Should().NotStartWith("album:mb:", "no track carries the release id any more, so it was re-keyed in place");
        (await _h.ItemsAsync(CatalogItemType.Album)).Should().HaveCount(2).And.OnlyContain(a => a.ParentId == artist.Id);
        (await _h.ItemsAsync(CatalogItemType.Track)).Should().HaveCount(3);
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }
}

/******************************************************************
 *  Identity: hints and merges
 ******************************************************************/

/// <summary> Bound-sibling hints never misattribute a film; re-key and merge refuse what would corrupt identity. </summary>
[Collection("EnvConfigOverrides")]
public sealed class IdentityIntegrityTests : IDisposable
{
    private readonly LibraryHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task A_year_less_title_folder_never_lends_a_bound_film_to_a_film_of_another_year()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video, "Movies");
        _h.Write("Movies/Harbor Lights/Harbor Lights (1984) {tmdb-9001}.mkv");
        await _h.ScanAsync(library);
        var original = (await _h.ItemsAsync(CatalogItemType.Movie)).Single();
        original.IdentityKey.Should().Be(IdentityKeys.MovieTmdb(9001));

        _h.Write("Movies/Harbor Lights/Harbor Lights (2021).mkv", new FakeMedia { Width = 3840, Height = 2160 });
        _h.Write("Movies/Harbor Lights/Harbor.Lights.1984.1080p.BluRay.mkv");
        await _h.ScanAsync(library);

        var movies = await _h.ItemsAsync(CatalogItemType.Movie);
        movies.Should().HaveCount(2);
        var remake = movies.Single(m => m.Id != original.Id);
        (remake.Year, remake.TmdbId).Should().Be((2021, (int?)null));
        remake.IdentityKey.Should().StartWith("movie:local:");
        var file2021 = await _h.FileAsync("Movies/Harbor Lights/Harbor Lights (2021).mkv");
        (await _h.ItemsOfFileAsync(file2021.Id)).Should().Equal([remake.Id], "a different year is a different film, never a version of 9001");
        var sameFilm = await _h.FileAsync("Movies/Harbor Lights/Harbor.Lights.1984.1080p.BluRay.mkv");
        (await _h.ItemsOfFileAsync(sameFilm.Id)).Should().Equal([original.Id], "the same title and year still joins the bound film");
    }

    [Fact]
    public async Task Tagged_and_untagged_files_of_one_film_indexed_in_one_batch_become_one_title()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Movie Title (2010)/Movie Title (2010) {tmdb-603}.mkv");
        _h.Write("Movie Title (2010)/Movie Title (2010).mkv", new FakeMedia { Width = 1280, Height = 720 });
        await _h.ScanAsync(library);   // one insert batch; the tagged file sorts first

        var movie = (await _h.ItemsAsync(CatalogItemType.Movie)).Should().ContainSingle("the untagged file sees its sibling bound earlier in the batch").Subject;
        movie.IdentityKey.Should().Be(IdentityKeys.MovieTmdb(603));
        await using var db = _h.Db();
        (await db.CatalogItemFiles.CountAsync(l => l.CatalogItemId == movie.Id)).Should().Be(2);
    }

    [Fact]
    public async Task A_rekey_onto_a_key_held_by_another_type_is_refused_and_rolled_back()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Kappa Film (2011)/Kappa Film (2011).mkv");
        _h.Write("Kappa Show/Season 1/Kappa Show S01E01.mkv");
        await _h.ScanAsync(library);
        var movie = (await _h.ItemsAsync(CatalogItemType.Movie)).Single();
        var show = (await _h.ItemsAsync(CatalogItemType.Show)).Single();

        var result = await _h.Identity.ReKeyAsync(movie.Id, show.IdentityKey!);

        result.Succeeded.Should().BeFalse("a movie cannot be merged into a show");
        result.Error.Should().Be(IdentityOperationError.TypeMismatch);
        (await _h.ItemAsync(movie.Id)).IdentityKey.Should().Be(movie.IdentityKey, "nothing was committed");
        (await _h.ItemAsync(show.Id)).IdentityKey.Should().Be(show.IdentityKey);
        var file = await _h.FileAsync("Kappa Film (2011)/Kappa Film (2011).mkv");
        (await _h.ItemsOfFileAsync(file.Id)).Should().Equal(movie.Id);
    }

    [Fact]
    public async Task An_album_merge_keeps_a_recording_that_appears_at_two_positions()
    {
        const string recording = "d4d4d4d4-4444-4444-8444-000000000004";
        CatalogItem Item(CatalogItemType type, string title, string? key = null, int? parent = null, int? disc = null, int? number = null) => new()
        {
            Type = type, Title = title, NormalizedTitle = TitleNormalizer.Normalize(title), SortTitle = TitleNormalizer.SortTitle(title),
            IdentityKey = key, ParentId = parent, ParentIndex = disc, Index = number, MatchState = MatchState.Local,
            MusicBrainzId = type == CatalogItemType.Track ? recording : null, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };

        int target, source, kept, repeated;
        await using (var db = _h.Db())
        {
            var targetAlbum = Item(CatalogItemType.Album, "Deluxe", "album:test-target");
            var sourceAlbum = Item(CatalogItemType.Album, "Deluxe", "album:test-source");
            db.CatalogItems.AddRange(targetAlbum, sourceAlbum);
            await db.SaveChangesAsync();
            var targetTrack = Item(CatalogItemType.Track, "Echo", parent: targetAlbum.Id, disc: 1, number: 4);
            var sourceTrack = Item(CatalogItemType.Track, "Echo", parent: sourceAlbum.Id, disc: 1, number: 4);
            var bonusTrack = Item(CatalogItemType.Track, "Echo", parent: sourceAlbum.Id, disc: 2, number: 1);   // the same recording again
            db.CatalogItems.AddRange(targetTrack, sourceTrack, bonusTrack);
            await db.SaveChangesAsync();
            (target, source, kept, repeated) = (targetAlbum.Id, sourceAlbum.Id, targetTrack.Id, bonusTrack.Id);
        }
        var user = await _h.AddUserAsync("listener-d");
        await _h.SetStateAsync(user, repeated, playCount: 2);

        (await _h.Identity.MergeItemsAsync(source, target)).Succeeded.Should().BeTrue();

        var tracks = (await _h.ItemsAsync(CatalogItemType.Track)).Where(t => t.ParentId == target).OrderBy(t => t.ParentIndex).ToList();
        tracks.Select(t => (t.ParentIndex, t.Index)).Should().Equal([(1, 4), (2, 1)], "disc 2 track 1 is not a version of disc 1 track 4");
        tracks.Select(t => t.Id).Should().Equal(kept, repeated);
        await using var check = _h.Db();
        (await check.UserItemStates.AsNoTracking().SingleAsync()).Should().Match<UserItemState>(s => s.CatalogItemId == repeated && s.PlayCount == 2);
    }
}

/******************************************************************
 *  Scans: folder edits, guard, empty shares, retries
 ******************************************************************/

/// <summary> A folder edit or remount never hides or re-creates a library; refused scans retry soon; failures are retried. </summary>
[Collection("EnvConfigOverrides")]
public sealed class ScanSafetyTests : IDisposable
{
    private readonly LibraryHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Pointing_a_library_at_the_same_files_under_a_new_path_keeps_every_file_title_and_state()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video, "mount-a");
        _h.Write("mount-a/Film A (2001)/Film A (2001).mkv");
        _h.Write("mount-a/Film B (2002)/Film B (2002).mkv");
        _h.Write("mount-a/Show X/Season 1/Show X S01E01.mkv");
        await _h.ScanAndProbeAsync(library);
        var filmA = await _h.FileAsync("mount-a/Film A (2001)/Film A (2001).mkv");
        var movie = (await _h.ItemsOfFileAsync(filmA.Id)).Single();
        var user = await _h.AddUserAsync("viewer-m");
        await _h.SetStateAsync(user, movie, position: 600, lastFileId: filmA.Id);
        List<(int Id, string FileName)> before;
        int items;
        await using (var db = _h.Db())
        {
            before = (await db.LibraryFiles.AsNoTracking().OrderBy(f => f.Id).ToListAsync()).Select(f => (f.Id, f.FileName)).ToList();
            items = await db.CatalogItems.CountAsync();
        }

        // A remount (e.g. /Volumes/Media → /mnt/media): the same files under a new folder.
        Directory.Move(_h.PathOf("mount-a"), _h.PathOf("mount-b"));
        await IntegrityFixtures.SetFoldersAsync(_h, library, "mount-b");
        var result = await _h.ScanAsync(library);

        result.GuardTripped.Should().BeFalse();
        (result.Counts.FilesRebound, result.Counts.FilesAdded, result.Counts.FilesMissing).Should().Be((3, 0, 0));
        await using var check = _h.Db();
        var after = await check.LibraryFiles.AsNoTracking().OrderBy(f => f.Id).ToListAsync();
        after.Select(f => (f.Id, f.FileName)).Should().Equal(before, "every file keeps its id");
        after.Should().OnlyContain(f => f.MissingSince == null && f.Path.Contains("mount-b"));
        (await check.LibraryFileMembers.CountAsync(m => m.LibraryId == library)).Should().Be(3);
        (await check.CatalogItems.CountAsync()).Should().Be(items, "no duplicate titles");
        (await check.UserItemStates.AsNoTracking().SingleAsync()).LastFileId.Should().Be(filmA.Id);
        (await _h.ItemsOfFileAsync(filmA.Id)).Should().Equal(movie);
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_mistyped_library_folder_trips_the_guard_instead_of_hiding_the_whole_library()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video, "movies");
        for (var i = 0; i < 3; i++) _h.Write($"movies/Film {i} (200{i})/Film {i} (200{i}).mkv");
        await _h.ScanAsync(library);
        Directory.CreateDirectory(_h.PathOf("movis"));
        await IntegrityFixtures.SetFoldersAsync(_h, library, "movis");

        var refused = await _h.ScanAsync(library);

        refused.GuardTripped.Should().BeTrue("files leaving with no library left vanish like missing ones");
        refused.Warnings.Should().Contain(w => w.Contains(LibraryScanner.MissingGuardMarker) && w.Contains("3 of 3"));
        await using (var db = _h.Db())
        {
            (await db.LibraryFileMembers.CountAsync(m => m.LibraryId == library)).Should().Be(3, "nothing changed");
            (await db.LibraryFiles.CountAsync(f => f.MissingSince != null)).Should().Be(0);
            (await db.CatalogItems.CountAsync(i => i.Type == CatalogItemType.Movie && i.IsAvailable)).Should().Be(3);
        }

        (await _h.ScanAsync(library, new LibraryScanOptions { IgnoreMissingGuard = true })).GuardTripped.Should().BeFalse();
        await using var check = _h.Db();
        (await check.LibraryFileMembers.CountAsync()).Should().Be(0, "the admin's override applies the edit");
        (await check.LibraryFiles.CountAsync(f => f.MissingSince != null)).Should().Be(3);
    }

    [Fact]
    public async Task Files_another_library_still_holds_leave_an_edited_library_without_tripping_the_guard()
    {
        var everything = await _h.CreateLibraryAsync(LibraryKind.Video);
        var movies = await _h.CreateLibraryAsync(LibraryKind.Video, "movies");
        for (var i = 0; i < 3; i++) _h.Write($"movies/Film {i} (200{i})/Film {i} (200{i}).mkv");
        _h.Write("films/Other (2010)/Other (2010).mkv");
        await _h.ScanAsync(everything);
        await _h.ScanAsync(movies);
        await IntegrityFixtures.SetFoldersAsync(_h, movies, "films");

        var result = await _h.ScanAsync(movies);

        result.GuardTripped.Should().BeFalse("the files stay available through the other library");
        await using var db = _h.Db();
        (await db.LibraryFileMembers.CountAsync(m => m.LibraryId == movies)).Should().Be(1);
        (await db.LibraryFiles.CountAsync(f => f.MissingSince != null)).Should().Be(0);
    }

    [Fact]
    public async Task A_library_repointed_to_copies_of_another_librarys_files_never_moves_a_row_back_and_forth()
    {
        // Two libraries cover share-a. Its films are copied to share-b and one library is repointed there; the
        // originals stay in share-a for the other library. Each copy becomes its own row, and from then on no
        // scan of either library rebinds, re-probes or rewrites anything.
        var everything = await _h.CreateLibraryAsync(LibraryKind.Video, "share-a");
        var kids = await _h.CreateLibraryAsync(LibraryKind.Video, "share-a");
        string[] films = ["Film Q (2005)/Film Q (2005).mkv", "Film R (2006)/Film R (2006).mkv"];
        foreach (var film in films) _h.Write("share-a/" + film);
        await _h.ScanAndProbeAsync(everything);
        await _h.ScanAndProbeAsync(kids);
        var originals = new List<int>();
        foreach (var film in films) originals.Add((await _h.FileAsync("share-a/" + film)).Id);
        int items;
        await using (var db = _h.Db()) items = await db.CatalogItems.CountAsync();

        foreach (var film in films) IntegrityFixtures.CopyFile(_h, "share-a/" + film, "share-b/" + film);
        await IntegrityFixtures.SetFoldersAsync(_h, kids, "share-b");
        var repointed = await _h.ScanAndProbeAsync(kids);
        var settled = await IntegrityFixtures.FileSnapshotAsync(_h);
        var probes = _h.Probe.Calls.Count;
        var revisions = ((await IntegrityFixtures.LibraryRowAsync(_h, everything)).Revision, (await IntegrityFixtures.LibraryRowAsync(_h, kids)).Revision);
        var rebound = new List<int>();
        var snapshots = new List<string>();
        for (var round = 0; round < 3; round++)
            foreach (var library in new[] { everything, kids })
            {
                rebound.Add((await _h.ScanAndProbeAsync(library)).Counts.FilesRebound);
                snapshots.Add(await IntegrityFixtures.FileSnapshotAsync(_h));
            }

        rebound.Should().OnlyContain(r => r == 0, "a row is never moved between the two libraries' copies");
        snapshots.Should().OnlyContain(s => s == settled, "every row keeps its path and memberships after every scan of either library");
        _h.Probe.Calls.Count.Should().Be(probes, "nothing is re-probed");
        repointed.GuardTripped.Should().BeFalse("the originals stay available through the other library");
        (repointed.Counts.FilesRebound, repointed.Counts.FilesAdded).Should().Be((0, 2), "a copy beside an original still in place is not a move");
        ((await IntegrityFixtures.LibraryRowAsync(_h, everything)).Revision, (await IntegrityFixtures.LibraryRowAsync(_h, kids)).Revision)
            .Should().Be(revisions, "nothing changed, so no library.changed");
        await using var check = _h.Db();
        foreach (var (film, id) in films.Zip(originals))
        {
            (await check.LibraryFiles.AsNoTracking().SingleAsync(f => f.Id == id)).Path.Should().Be(_h.PathOf("share-a/" + film), "the original stays in place");
            (await check.LibraryFileMembers.Where(m => m.LibraryFileId == id).Select(m => m.LibraryId).ToListAsync()).Should().Equal(everything);
            var copy = await _h.FileAsync("share-b/" + film);
            (await check.LibraryFileMembers.Where(m => m.LibraryFileId == copy.Id).Select(m => m.LibraryId).ToListAsync()).Should().Equal(kids);
            (await _h.ItemsOfFileAsync(copy.Id)).Should().Equal(await _h.ItemsOfFileAsync(id), "the copy is another version of the same title");
        }
        (await check.LibraryFiles.CountAsync(f => f.NextProbeAt != null || f.MissingSince != null)).Should().Be(0);
        (await check.CatalogItems.CountAsync()).Should().Be(items, "no duplicate titles");
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Libraries_sharing_a_remounted_folder_and_edited_one_at_a_time_keep_one_row_with_both_memberships()
    {
        var first = await _h.CreateLibraryAsync(LibraryKind.Video, "Volumes/Media");
        var second = await _h.CreateLibraryAsync(LibraryKind.Video, "Volumes/Media");
        _h.Write("Volumes/Media/Film R (2006)/Film R (2006).mkv");
        _h.Write("Volumes/Media/Film S (2007)/Film S (2007).mkv");
        await _h.ScanAndProbeAsync(first);
        await _h.ScanAndProbeAsync(second);
        var fileR = await _h.FileAsync("Volumes/Media/Film R (2006)/Film R (2006).mkv");
        var movieR = (await _h.ItemsOfFileAsync(fileR.Id)).Single();
        var user = await _h.AddUserAsync("viewer-o");
        await _h.SetStateAsync(user, movieR, position: 300, lastFileId: fileR.Id);
        List<int> ids;
        int items;
        await using (var db = _h.Db())
        {
            ids = await db.LibraryFiles.AsNoTracking().OrderBy(f => f.Id).Select(f => f.Id).ToListAsync();
            items = await db.CatalogItems.CountAsync();
        }

        // The share moves to a new mount point; the old mount point is left behind, empty.
        Directory.CreateDirectory(_h.PathOf("mnt"));
        Directory.Move(_h.PathOf("Volumes/Media"), _h.PathOf("mnt/media"));
        Directory.CreateDirectory(_h.PathOf("Volumes/Media"));
        await IntegrityFixtures.SetFoldersAsync(_h, first, "mnt/media");
        var firstEdited = await _h.ScanAsync(first);
        var secondNotYetEdited = await _h.ScanAsync(second);
        await IntegrityFixtures.SetFoldersAsync(_h, second, "mnt/media");
        var secondEdited = await _h.ScanAsync(second);
        var settled = await _h.ScanAsync(first);

        (firstEdited.Counts.FilesRebound, firstEdited.Counts.FilesAdded).Should().Be((2, 0), "the other library still holding the rows must not stop the move");
        new[] { firstEdited, secondNotYetEdited, secondEdited, settled }.Should().OnlyContain(r => !r.GuardTripped);
        new[] { firstEdited, secondEdited, settled }.Should().OnlyContain(r => r.Counts.FilesMissing == 0);
        (secondEdited.Counts.FilesRebound, settled.Counts.FilesRebound, settled.Counts.FilesAdded).Should().Be((0, 0, 0));
        await using var check = _h.Db();
        (await check.LibraryFiles.AsNoTracking().OrderBy(f => f.Id).Select(f => f.Id).ToListAsync()).Should().Equal(ids, "one row per file, same ids");
        (await check.LibraryFiles.AsNoTracking().ToListAsync()).Should().OnlyContain(f => f.MissingSince == null && f.Path.Contains("mnt"));
        foreach (var id in ids)
            (await check.LibraryFileMembers.Where(m => m.LibraryFileId == id).Select(m => m.LibraryId).OrderBy(l => l).ToListAsync())
                .Should().Equal(new[] { first, second }.Order());
        (await check.CatalogItems.CountAsync()).Should().Be(items, "no duplicate titles");
        (await _h.ItemsOfFileAsync(fileR.Id)).Should().Equal(movieR);
        (await check.UserItemStates.AsNoTracking().SingleAsync()).LastFileId.Should().Be(fileR.Id);
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_library_repointed_to_a_copy_of_its_only_folder_keeps_its_rows()
    {
        // No other library holds the originals: the copy is where the library's files now live (copy, then repoint).
        var library = await _h.CreateLibraryAsync(LibraryKind.Video, "old-share");
        _h.Write("old-share/Film T (2008)/Film T (2008).mkv");
        _h.Write("old-share/Film U (2009)/Film U (2009).mkv");
        await _h.ScanAndProbeAsync(library);
        List<int> ids;
        await using (var db = _h.Db()) ids = await db.LibraryFiles.AsNoTracking().OrderBy(f => f.Id).Select(f => f.Id).ToListAsync();

        IntegrityFixtures.CopyFile(_h, "old-share/Film T (2008)/Film T (2008).mkv", "new-share/Film T (2008)/Film T (2008).mkv");
        IntegrityFixtures.CopyFile(_h, "old-share/Film U (2009)/Film U (2009).mkv", "new-share/Film U (2009)/Film U (2009).mkv");
        await IntegrityFixtures.SetFoldersAsync(_h, library, "new-share");
        var result = await _h.ScanAsync(library);

        result.GuardTripped.Should().BeFalse();
        (result.Counts.FilesRebound, result.Counts.FilesAdded, result.Counts.FilesMissing).Should().Be((2, 0, 0));
        await using var check = _h.Db();
        var after = await check.LibraryFiles.AsNoTracking().OrderBy(f => f.Id).ToListAsync();
        after.Select(f => f.Id).Should().Equal(ids, "every file keeps its id");
        after.Should().OnlyContain(f => f.MissingSince == null && f.Path.Contains("new-share"));
    }

    [Fact]
    public async Task An_empty_share_inside_a_library_folder_is_protected_but_an_emptied_movie_folder_is_not()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("nas2/Film A (2001)/Film A (2001).mkv");
        _h.Write("Film C (2003)/Film C (2003).mkv");
        for (var i = 0; i < 8; i++) _h.Write($"Other {i} (201{i})/Other {i} (201{i}).mkv");
        await _h.ScanAsync(library);

        // The share mounted at nas2 goes away (its mount point lists as empty); Film C's file is deleted, its folder kept.
        Directory.Delete(_h.PathOf("nas2/Film A (2001)"), recursive: true);
        File.Delete(_h.PathOf("Film C (2003)/Film C (2003).mkv"));
        var result = await _h.ScanAsync(library);

        result.GuardTripped.Should().BeFalse();
        result.Warnings.Should().ContainSingle(w => w.Contains("nas2") && w.Contains("empty"));
        (await _h.FileAsync("nas2/Film A (2001)/Film A (2001).mkv")).MissingSince.Should().BeNull("an unmounted share is not a delete");
        (await _h.FileAsync("Film C (2003)/Film C (2003).mkv")).MissingSince.Should().NotBeNull("a deleted movie still goes missing");
    }

    [Fact]
    public async Task A_scan_the_guard_refused_keeps_the_last_completed_time()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        for (var i = 0; i < 4; i++) _h.Write($"Film {i} (200{i})/Film {i} (200{i}).mkv");
        await _h.ScanAsync(library);
        var applied = await IntegrityFixtures.LibraryRowAsync(_h, library);

        for (var i = 0; i < 2; i++) File.Delete(_h.PathOf($"Film {i} (200{i})/Film {i} (200{i}).mkv"));
        (await _h.ScanAsync(library)).GuardTripped.Should().BeTrue();

        var refused = await IntegrityFixtures.LibraryRowAsync(_h, library);
        refused.LastScanCompletedAt.Should().Be(applied.LastScanCompletedAt, "nothing was applied, so 'last scanned' and the interval clock stay");
        refused.LastScanStartedAt.Should().BeAfter(applied.LastScanCompletedAt!.Value, "the refused attempt is recorded (the scheduler retries it soon)");
        refused.LastScanWarning.Should().Contain(LibraryScanner.MissingGuardMarker);

        (await _h.ScanAsync(library, new LibraryScanOptions { IgnoreMissingGuard = true })).GuardTripped.Should().BeFalse();
        (await IntegrityFixtures.LibraryRowAsync(_h, library)).LastScanCompletedAt.Should().BeAfter(refused.LastScanStartedAt!.Value);
    }

    [Fact]
    public async Task A_queued_scan_that_throws_is_queued_again_with_its_override()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        var scans = _h.Services.GetRequiredService<LibraryScanService>();
        _h.Writes.FailWhen = text => text.Contains("FROM \"Libraries\"", StringComparison.Ordinal);
        try
        {
            var request = new LibraryScanService.ScanRequest(library, null, DateTime.UtcNow, IgnoreMissingGuard: true);
            var run = () => scans.RunAsync(request, CancellationToken.None);
            await run.Should().NotThrowAsync("the worker keeps running");
        }
        finally
        {
            _h.Writes.FailWhen = null;
        }

        var requeued = scans.Pending.Should().ContainSingle().Subject;
        (requeued.LibraryId, requeued.Folder, requeued.IgnoreMissingGuard).Should().Be((library, (string?)null, true), "the 'scan anyway' override is kept");
        requeued.DueAt.Should().BeAfter(DateTime.UtcNow.AddSeconds(30), "retried after a short delay, not in a loop");
    }
}

/******************************************************************
 *  Events and revisions
 ******************************************************************/

/// <summary> Output re-encodes keep their file facts current; every library whose items changed gets a new revision. </summary>
[Collection("EnvConfigOverrides")]
public sealed class EventAndRevisionIntegrityTests : IDisposable
{
    private readonly LibraryHarness _h = new();

    public void Dispose() => _h.Dispose();

    private async Task<long> RevisionAsync(int libraryId) => (await IntegrityFixtures.LibraryRowAsync(_h, libraryId)).Revision;

    private async Task<List<int>> MembershipsAsync(int fileId)
    {
        await using var db = _h.Db();
        return await db.LibraryFileMembers.AsNoTracking().Where(m => m.LibraryFileId == fileId).Select(m => m.LibraryId).OrderBy(id => id).ToListAsync();
    }

    [Fact]
    public async Task Both_overlapping_libraries_get_a_new_revision_when_a_shared_file_goes_missing()
    {
        var everything = await _h.CreateLibraryAsync(LibraryKind.Video);
        var shared = await _h.CreateLibraryAsync(LibraryKind.Video, "shared");
        _h.Write("shared/Film S (2005)/Film S (2005).mkv");
        for (var i = 0; i < 5; i++) _h.Write($"Other {i} (201{i})/Other {i} (201{i}).mkv");
        await _h.ScanAsync(everything);
        await _h.ScanAsync(shared);
        var sharedRevision = await RevisionAsync(shared);

        var published = new ConcurrentQueue<int>();
        var notifier = _h.Services.GetRequiredService<LibraryChangeNotifier>();
        void Record(LibraryChange change) => published.Enqueue(change.LibraryId);
        notifier.Changed += Record;
        File.Delete(_h.PathOf("shared/Film S (2005)/Film S (2005).mkv"));
        await _h.ScanAsync(everything);   // only the library that covers everything scans
        notifier.Changed -= Record;

        (await RevisionAsync(shared)).Should().BeGreaterThan(sharedRevision, "its only item became unavailable too");
        published.Should().Contain(shared, "library.changed must reach players of the other library");
        await using var db = _h.Db();
        (await db.CatalogItemLibraries.CountAsync(l => l.LibraryId == shared)).Should().Be(0);
    }

    [Fact]
    public async Task A_repeated_keep_both_encode_refreshes_the_fingerprint_flag_and_memberships()
    {
        var movies = await _h.CreateLibraryAsync(LibraryKind.Video, "movies");
        var source = _h.Write("movies/Nu Film (2007)/Nu Film (2007).mkv");
        await _h.ScanAsync(movies);
        var output = _h.Write("outside/Nu Film (2007) [snacks].mkv", new FakeMedia { Nonce = "first encode" });
        await _h.Events.HandleAsync(IntegrityFixtures.Event(MediaFileEventKind.OutputProduced, source, output), CancellationToken.None);
        var first = await _h.FileAsync("outside/Nu Film (2007) [snacks].mkv");
        first.IsExternalOutput.Should().BeTrue();
        (await MembershipsAsync(first.Id)).Should().Equal(movies);

        // The output folder becomes a library of its own, and the title is encoded again onto the same output path.
        var encodes = await _h.CreateLibraryAsync(LibraryKind.Video, "outside");
        _h.Write("outside/Nu Film (2007) [snacks].mkv", new FakeMedia { Nonce = "second encode with different bytes", Width = 3840, Height = 2160 });
        await _h.Events.HandleAsync(IntegrityFixtures.Event(MediaFileEventKind.OutputProduced, source, output), CancellationToken.None);

        var second = await _h.FileAsync("outside/Nu Film (2007) [snacks].mkv");
        second.Id.Should().Be(first.Id);
        second.Fingerprint.Should().Be(FileFingerprint.TryCompute(output)).And.NotBe(first.Fingerprint, "a later move must be rebindable by fingerprint");
        second.IsExternalOutput.Should().BeFalse("it lies inside a library folder now");
        (await MembershipsAsync(second.Id)).Should().Equal([encodes], "the stale membership is dropped");
        var sourceFile = await _h.FileAsync("movies/Nu Film (2007)/Nu Film (2007).mkv");
        (await _h.ItemsOfFileAsync(second.Id)).Should().Equal(await _h.ItemsOfFileAsync(sourceFile.Id));
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }
}

/******************************************************************
 *  Module database logging
 ******************************************************************/

/// <summary> The module's SQL is logged at Debug, so an import cannot flood the console or roll the transcoder's file log. </summary>
[Collection("EnvConfigOverrides")]
public sealed class MediaServerDatabaseLoggingTests
{
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, LogLevel Level, int EventId)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose() { }

        private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => owner.Entries.Enqueue((category, logLevel, eventId.Id));
        }
    }

    [Fact]
    public async Task Executed_commands_of_the_module_context_are_logged_at_debug_only()
    {
        var capture = new CapturingLoggerProvider();
        using var ctx = new MediaServerTestContext(services => services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(capture)));
        await ctx.SetEnabledAsync(true);
        var factory = ctx.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
            await db.Libraries.CountAsync();

        var executed = capture.Entries.Where(e => e.EventId == RelationalEventId.CommandExecuted.Id).ToList();
        executed.Should().NotBeEmpty("the event still exists for debugging");
        executed.Should().OnlyContain(e => e.Level == LogLevel.Debug, "at Information a library import floods the console and the file log");
    }
}

/******************************************************************
 *  API reference
 ******************************************************************/

/// <summary> The control-panel API reference documents the library fields the API accepts and returns. </summary>
public sealed class MediaServerLibraryDocsTests
{
    [Fact]
    public async Task The_library_rows_document_trickplayEnabled_in_the_shape_and_both_bodies()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Snacks.sln"))) root = root.Parent;
        var html = await File.ReadAllTextAsync(Path.Combine(root!.FullName, "Snacks", "wwwroot", "docs", "index.html"));
        var rows = System.Text.RegularExpressions.Regex.Matches(html, "<tr class=\"api-row\">.*?</tr>", System.Text.RegularExpressions.RegexOptions.Singleline)
                                                     .Select(m => m.Value).ToList();

        string Row(string method, string path) => rows.Single(r => r.Contains($"method {method}\"") && r.Contains($"<code>{path}</code>"));
        Row("get", "/api/media-server/libraries").Should().Contain("trickplayEnabled", "the Library shape");
        Row("post", "/api/media-server/libraries").Should().Contain("trickplayEnabled?", "the create body");
        Row("put", "/api/media-server/libraries/{id}").Should().Contain("trickplayEnabled?", "the update body");
    }
}
