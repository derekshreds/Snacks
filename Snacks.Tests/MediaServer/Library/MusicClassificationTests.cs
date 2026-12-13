using FluentAssertions;
using Newtonsoft.Json;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Identity;
using Snacks.Models;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary>
///     Music classification: ffprobe tag mapping (<see cref="MusicTrackTags.FromProbe"/>, using the JSON
///     shapes FFmpeg actually emits for FLAC/Ogg/MP4/MP3), file-name fallbacks, disc roots and the
///     folder-level album/artist/compilation decisions of <see cref="MusicFolderClassifier"/>.
///     All names are synthetic.
/// </summary>
public sealed class MusicClassificationTests
{
    private static readonly string[] Roots = ["/music", @"M:\Music"];

    private const string ReleaseA = "11111111-1111-1111-1111-111111111111";
    private const string ReleaseB = "66666666-6666-6666-6666-666666666666";
    private const string Recording = "22222222-2222-2222-2222-222222222222";
    private const string ArtistMbid = "33333333-3333-3333-3333-333333333333";
    private const string AlbumArtistMbid = "44444444-4444-4444-4444-444444444444";

    private static ProbeResult Probe(string json) => JsonConvert.DeserializeObject<ProbeResult>(json)!;

    private static MusicTrackInput Track(string path, string? title = null, string? artist = null, string? album = null,
                                         string? albumArtist = null, int? track = null, int? disc = null, int? year = null,
                                         bool? compilation = null, string? release = null, string? recording = null,
                                         string? artistId = null, string? albumArtistId = null, bool cover = false)
        => new(path, new MusicTrackTags
        {
            Title = title,
            Artists = artist == null ? [] : MusicTrackTags.SplitValues(artist),
            AlbumArtists = albumArtist == null ? [] : [albumArtist],
            Album = album,
            Track = track,
            Disc = disc,
            Year = year,
            Compilation = compilation,
            MusicBrainzReleaseId = release,
            MusicBrainzRecordingId = recording,
            MusicBrainzArtistIds = artistId == null ? [] : [artistId],
            MusicBrainzAlbumArtistIds = albumArtistId == null ? [] : [albumArtistId],
            HasEmbeddedCover = cover,
        }, 200);

    private static MusicFolderClassification Classify(string discRoot, params MusicTrackInput[] tracks)
        => MusicFolderClassifier.ClassifyMusicFolder(discRoot, tracks, Roots);

    /******************************************************************
     *  Tag mapping from real ffprobe JSON shapes
     ******************************************************************/

    [Fact]
    public void Flac_format_tags_with_repeated_fields_map_to_the_first_values()
    {
        var tags = MusicTrackTags.FromProbe(Probe($$"""
            { "streams": [ { "codec_type": "audio", "codec_name": "flac" } ],
              "format": { "tags": {
                "title": "Synth Title", "artist": "Synth Artist", "DISCTOTAL": "2", "album": "Synth Album",
                "album_artist": "Synth AA;Synth AA2", "track": "3/12;4", "date": "2019-05-03", "genre": "Rock;Pop",
                "compilation": "1", "MUSICBRAINZ_ALBUMID": "{{ReleaseA}}", "MUSICBRAINZ_TRACKID": "{{Recording}}",
                "MUSICBRAINZ_ARTISTID": "{{ArtistMbid}}", "MUSICBRAINZ_ALBUMARTISTID": "{{AlbumArtistMbid}}",
                "TRACKTOTAL": "12", "disc": "1/2;2" } } }
            """))!;

        tags.Title.Should().Be("Synth Title");
        tags.Artists.Should().Equal("Synth Artist");
        tags.AlbumArtists.Should().Equal("Synth AA", "Synth AA2");
        tags.Album.Should().Be("Synth Album");
        (tags.Track, tags.TrackTotal, tags.Disc, tags.DiscTotal).Should().Be((3, 12, 1, 2));
        tags.Year.Should().Be(2019);
        tags.Genres.Should().Equal("Rock", "Pop");
        tags.Compilation.Should().BeTrue();
        tags.MusicBrainzReleaseId.Should().Be(ReleaseA);
        tags.MusicBrainzRecordingId.Should().Be(Recording);
        tags.MusicBrainzArtistIds.Should().Equal(ArtistMbid);
        tags.MusicBrainzAlbumArtistIds.Should().Equal(AlbumArtistMbid);
        tags.HasEmbeddedCover.Should().BeFalse();
    }

    [Fact]
    public void Ogg_and_opus_tags_on_the_stream_are_used_when_the_container_has_none()
    {
        var tags = MusicTrackTags.FromProbe(Probe("""
            { "streams": [ { "codec_type": "audio", "codec_name": "opus",
                "tags": { "title": "Stream Title", "artist": "A;B", "album": "Stream Album", "track": "7", "DISCNUMBER": "2" } } ],
              "format": { } }
            """))!;

        tags.Title.Should().Be("Stream Title");
        tags.Artists.Should().Equal("A", "B");
        tags.Album.Should().Be("Stream Album");
        tags.Track.Should().Be(7);
        tags.Disc.Should().Be(2);
    }

    [Fact]
    public void Mp4_and_id3_spellings_map_to_the_same_fields()
    {
        var mp4 = MusicTrackTags.FromProbe(Probe($$"""
            { "streams": [ { "codec_type": "audio", "codec_name": "aac" },
                           { "codec_type": "video", "codec_name": "mjpeg", "disposition": { "attached_pic": 1 } } ],
              "format": { "tags": { "title": "T", "album_artist": "AA", "track": "3/12", "disc": "1/2", "date": "2019",
                                    "compilation": "1", "MusicBrainz Album Id": "{{ReleaseA.ToUpperInvariant()}}" } } }
            """))!;
        var mp3 = MusicTrackTags.FromProbe(Probe($$"""
            { "streams": [ { "codec_type": "audio", "codec_name": "mp3" } ],
              "format": { "tags": { "date": "2018", "compilation": "0", "MusicBrainz Artist Id": "{{ArtistMbid}}/{{AlbumArtistMbid}}",
                                    "MusicBrainz Track Id": "{{Recording}}", "albumartist": "Alt AA" } } }
            """))!;

        mp4.MusicBrainzReleaseId.Should().Be(ReleaseA);
        mp4.HasEmbeddedCover.Should().BeTrue();
        (mp4.Track, mp4.Disc, mp4.Year, mp4.Compilation).Should().Be((3, 1, 2019, true));
        mp3.Year.Should().Be(2018);
        mp3.Compilation.Should().BeFalse();
        mp3.MusicBrainzArtistIds.Should().Equal(ArtistMbid, AlbumArtistMbid);
        mp3.MusicBrainzRecordingId.Should().Be(Recording);
        mp3.AlbumArtists.Should().Equal("Alt AA");
    }

    [Theory]
    [InlineData("""{ "streams": [], "format": { "tags": { "title": "Junk" } } }""")]
    [InlineData("""{ "streams": [ { "codec_type": "video", "codec_name": "h264" } ] }""")]
    [InlineData("{}")]
    public void Failed_or_audio_less_probes_produce_no_tags(string json)
        => MusicTrackTags.FromProbe(Probe(json)).Should().BeNull();

    [Theory]
    [InlineData("3", 3, null)]
    [InlineData("03/12", 3, 12)]
    [InlineData("3/12;4", 3, 12)]
    [InlineData(" 7 ", 7, null)]
    [InlineData("0", null, null)]
    [InlineData("A1", null, null)]
    [InlineData("", null, null)]
    public void Number_pairs(string value, int? number, int? total)
        => MusicTrackTags.ParseNumberPair(value).Should().Be((number, total));

    [Theory]
    [InlineData("2019-05-03", 2019)]
    [InlineData("2019", 2019)]
    [InlineData("03.05.2019", 2019)]
    [InlineData("0000", null)]
    [InlineData("unknown", null)]
    public void Years(string value, int? year) => MusicTrackTags.ParseYear(value).Should().Be(year);

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("YES", true)]
    [InlineData("0", false)]
    [InlineData("1;1", true)]
    [InlineData("maybe", null)]
    public void Compilation_flags(string value, bool? flag) => MusicTrackTags.ParseFlag(value).Should().Be(flag);

    /******************************************************************
     *  File names and disc roots
     ******************************************************************/

    [Theory]
    [InlineData("/music/A/B/01 - First Song.flac", null, 1, null, "First Song")]
    [InlineData("/music/A/B/01. First Song.flac", null, 1, null, "First Song")]
    [InlineData("/music/A/B/01 First Song.flac", null, 1, null, "First Song")]
    [InlineData("/music/A/B/1-03 Third Song.flac", 1, 3, null, "Third Song")]
    [InlineData("/music/A/B/2.05 - Fifth.flac", 2, 5, null, "Fifth")]
    [InlineData("/music/A/B/101 - Disc One Track One.flac", 1, 1, null, "Disc One Track One")]
    [InlineData("/music/A/B/07 - Song - Live.flac", null, 7, null, "Song - Live")]
    [InlineData("/music/A/B/Artist Name - 04 - Fourth.mp3", null, 4, "Artist Name", "Fourth")]
    [InlineData("/music/Artist Name/B/Artist Name - Plain.mp3", null, null, "Artist Name", "Plain")]
    [InlineData("/music/A/B/05 - Song [snacks].m4a", null, 5, null, "Song")]
    [InlineData("/music/A/B/Untitled.mp3", null, null, null, "Untitled")]
    [InlineData("/music/A/B/04.flac", null, 4, null, "04")]
    public void Track_file_names(string path, int? disc, int? track, string? artist, string title)
    {
        var folderArtist = LibraryPaths.Relativize(path, Roots).Folders[0];
        MusicFolderClassifier.ParseTrackFileName(path, folderArtist).Should().Be((disc, track, artist, title));
    }

    [Theory]
    [InlineData("Disc 1", 1)]
    [InlineData("CD2", 2)]
    [InlineData("cd 3", 3)]
    [InlineData("Disk 04", 4)]
    [InlineData("Disc 1 - The Beginning", 1)]
    [InlineData("CD1 (Bonus)", 1)]
    public void Disc_folders(string name, int disc)
    {
        MusicFolderClassifier.TryParseDiscFolder(name, out var parsed).Should().BeTrue();
        parsed.Should().Be(disc);
    }

    [Theory]
    [InlineData("Discovery")]
    [InlineData("CDs")]
    [InlineData("Album")]
    public void Non_disc_folders(string name) => MusicFolderClassifier.TryParseDiscFolder(name, out _).Should().BeFalse();

    [Theory]
    [InlineData("/music/Artist/Album/01.flac", "/music/Artist/Album")]
    [InlineData("/music/Artist/Album/CD2/01.flac", "/music/Artist/Album")]
    [InlineData("/music/Artist/Album/Disc 1 - Live/01.flac", "/music/Artist/Album")]
    [InlineData("/music/CD1/01.flac", "/music/CD1")]
    [InlineData(@"M:\Music\Artist\Album\Disc 2\01.flac", @"M:\Music\Artist\Album")]
    [InlineData("/music/loose.mp3", "/music")]
    public void Disc_roots(string path, string discRoot) => MusicFolderClassifier.GetDiscRoot(path, Roots).Should().Be(discRoot);

    /******************************************************************
     *  Albums
     ******************************************************************/

    [Fact]
    public void A_single_artist_album_from_tags()
    {
        var result = Classify("/music/Artist A/Album One (2019)",
            Track("/music/Artist A/Album One (2019)/02 - Second.flac", "Second", "Artist A", "Album One", "Artist A", 2, year: 2019),
            Track("/music/Artist A/Album One (2019)/01 - First.flac", "First", "Artist A", "Album One", "Artist A", 1, year: 2019),
            Track("/music/Artist A/Album One (2019)/03 - Third.flac", "Third", "Artist A", "Album One", "Artist A", 3, year: 2019));

        var album = result.Albums.Should().ContainSingle().Subject;
        album.Title.Should().Be("Album One");
        album.TitleSource.Should().Be(MusicAlbumSource.Tags);
        album.AlbumArtist.Name.Should().Be("Artist A");
        album.IsCompilation.Should().BeFalse();
        album.Year.Should().Be(2019);
        album.DiscCount.Should().Be(1);
        album.IdentityKey.Should().Be(IdentityKeys.AlbumLocal(IdentityKeys.ArtistName("Artist A"), "Album One", 2019));
        album.LocalIdentityKey.Should().Be(album.IdentityKey);
        album.Tracks.Select(t => t.Title).Should().Equal("First", "Second", "Third");
        album.Tracks.Select(t => t.Identity).Should().Equal(
            new TrackIdentity(1, 1, "first", null), new TrackIdentity(1, 2, "second", null), new TrackIdentity(1, 3, "third", null));
        album.Tracks.Should().OnlyContain(t => t.ArtistName == "Artist A" && t.Artists.Single().Name == "Artist A");
    }

    [Fact]
    public void Multi_disc_folders_roll_up_into_one_album_with_disc_numbers_from_tags_or_folders()
    {
        var tagged = Classify("/music/Artist/Big Album",
            Track("/music/Artist/Big Album/Disc 1/01 - Opening.flac", "Opening", "Artist", "Big Album", track: 1, disc: 1),
            Track("/music/Artist/Big Album/Disc 2/01 - Encore.flac", "Encore", "Artist", "Big Album", track: 1, disc: 2));
        var untaggedDiscs = Classify("/music/Artist/Big Album",
            Track("/music/Artist/Big Album/CD1/01 - Opening.flac", "Opening", "Artist", "Big Album", track: 1),
            Track("/music/Artist/Big Album/CD2/01 - Encore.flac", "Encore", "Artist", "Big Album", track: 1));

        foreach (var result in new[] { tagged, untaggedDiscs })
        {
            var album = result.Albums.Should().ContainSingle().Subject;
            album.DiscCount.Should().Be(2);
            album.Tracks.Select(t => (t.Disc, t.Number)).Should().Equal((1, 1), (2, 1));
            album.Tracks.Select(t => t.Identity.Disc).Should().Equal(1, 2);
        }
        tagged.Albums[0].IdentityKey.Should().Be(untaggedDiscs.Albums[0].IdentityKey);
    }

    [Fact]
    public void Compilation_flag_makes_various_artists()
    {
        var result = Classify("/music/Compilations/Summer Hits",
            Track("/music/Compilations/Summer Hits/01.mp3", "Sun", "Band One", "Summer Hits", track: 1, compilation: true),
            Track("/music/Compilations/Summer Hits/02.mp3", "Sand", "Band Two", "Summer Hits", track: 2, compilation: true));

        var album = result.Albums.Should().ContainSingle().Subject;
        album.IsCompilation.Should().BeTrue();
        album.AlbumArtist.IsVariousArtists.Should().BeTrue();
        album.AlbumArtist.Key.Should().Be(IdentityKeys.VariousArtists);
        album.Tracks.Select(t => t.ArtistName).Should().Equal("Band One", "Band Two");
        album.Tracks.Select(t => t.Artists.Single().Name).Should().Equal("Band One", "Band Two");
    }

    [Fact]
    public void A_shared_album_tag_with_differing_artists_and_no_album_artist_is_a_compilation()
    {
        var result = Classify("/music/Mix/Road Trip",
            Track("/music/Mix/Road Trip/01.mp3", "One", "Singer One", "Road Trip", track: 1),
            Track("/music/Mix/Road Trip/02.mp3", "Two", "Singer Two", "Road Trip", track: 2),
            Track("/music/Mix/Road Trip/03.mp3", "Three", "Singer One", "Road Trip", track: 3));

        result.Albums.Should().ContainSingle().Which.Should().Match<MusicAlbumClassification>(
            album => album.IsCompilation && album.AlbumArtist.IsVariousArtists && album.Tracks.Count == 3);
    }

    [Theory]
    [InlineData("Various Artists")]
    [InlineData("VA")]
    [InlineData("V.A.")]
    [InlineData("various")]
    public void Various_artists_album_artist_spellings_are_compilations(string albumArtist)
    {
        var result = Classify("/music/X/Y", Track("/music/X/Y/01.mp3", "Song", "Someone", "Y", albumArtist, 1));

        result.Albums[0].IsCompilation.Should().BeTrue();
        result.Albums[0].AlbumArtist.Key.Should().Be(IdentityKeys.VariousArtists);
    }

    [Fact]
    public void An_album_artist_tag_wins_over_differing_track_artists()
    {
        var result = Classify("/music/Composer/Score",
            Track("/music/Composer/Score/01.flac", "Theme", "Orchestra", "Score", "Composer Name", 1),
            Track("/music/Composer/Score/02.flac", "Song", "Guest Singer", "Score", "Composer Name", 2));

        var album = result.Albums.Single();
        album.IsCompilation.Should().BeFalse();
        album.AlbumArtist.Name.Should().Be("Composer Name");
    }

    [Fact]
    public void Featured_artists_do_not_make_a_compilation_but_are_linked()
    {
        var result = Classify("/music/Lead/Record",
            Track("/music/Lead/Record/01.flac", "Solo", "Lead Artist", "Record", track: 1),
            Track("/music/Lead/Record/02.flac", "Duet", "Lead Artist feat. Guest Artist", "Record", track: 2),
            Track("/music/Lead/Record/03.flac", "Trio", "Lead Artist (ft. Second Guest)", "Record", track: 3));

        var album = result.Albums.Single();
        album.IsCompilation.Should().BeFalse();
        album.AlbumArtist.Name.Should().Be("Lead Artist");
        album.Tracks[1].Artists.Select(a => a.Name).Should().Equal("Lead Artist", "Guest Artist");
        album.Tracks[2].Artists.Select(a => a.Name).Should().Equal("Lead Artist", "Second Guest");
        album.Tracks[1].ArtistName.Should().Be("Lead Artist feat. Guest Artist");
    }

    [Fact]
    public void Separate_artist_tags_supply_identities_while_the_printed_credit_stays_on_the_track()
    {
        var tags = MusicTrackTags.FromProbe(Probe($$"""
            { "streams":[{"codec_type":"audio","tags":{
              "ARTIST":"North & South with Special Guest", "ARTISTS":"North & South;Special Guest",
              "ALBUMARTIST":"North & South featuring Special Guest","ALBUMARTISTS":"North & South;Special Guest",
              "MUSICBRAINZ_ARTISTID":"{{ArtistMbid}};{{AlbumArtistMbid}}", "ALBUM":"Record"
            } } ] }
            """));
        var album = Classify("/music/North & South/Record",
            new MusicTrackInput("/music/North & South/Record/song.flac", tags)).Albums.Single();
        album.AlbumArtist.Name.Should().Be("North & South");
        var song = album.Tracks.Single();
        song.ArtistName.Should().Be("North & South with Special Guest");
        song.Artists.Select(a => (a.Name, a.MusicBrainzId)).Should().Equal(("North & South", ArtistMbid), ("Special Guest", AlbumArtistMbid));
    }

    [Theory]
    [InlineData("Lead Artist & Guest")]
    [InlineData("Lead Artist and Guest")]
    [InlineData("Lead Artist, Guest")]
    [InlineData("Lead Artist/Guest")]
    [InlineData("Lead Artist + Guest")]
    [InlineData("Lead Artist x Guest")]
    [InlineData("Lead Artist vs. Guest")]
    [InlineData("Lead Artist with Guest")]
    [InlineData("Lead Artist (with Guest)")]
    [InlineData("Lead Artist ft Guest")]
    [InlineData("Lead Artist [featuring Guest]")]
    public void Collaborations_keep_the_album_together_and_credit_both_performers(string display)
    {
        var album = Classify("/music/Folder/Record",
            Track("/music/Folder/Record/01.mp3", "Solo", "Lead Artist", "Record", track: 1),
            Track("/music/Folder/Record/02.mp3", "Duet", display, "Record", track: 2)).Albums.Single();
        album.AlbumArtist.Name.Should().Be("Lead Artist");
        album.IsCompilation.Should().BeFalse();
        album.Tracks[1].ArtistName.Should().Be(display);
        album.Tracks[1].Artists.Select(a => a.Name).Should().Equal("Lead Artist", "Guest");
    }

    [Fact]
    public void An_album_of_duets_can_share_a_lead_even_without_a_solo_track()
    {
        var album = Classify("/music/Record",
            Track("/music/Record/01.mp3", "One", "Lead Artist & First Guest", "Record", track: 1),
            Track("/music/Record/02.mp3", "Two", "Lead Artist, Second Guest", "Record", track: 2)).Albums.Single();
        album.AlbumArtist.Name.Should().Be("Lead Artist");
        album.Tracks[0].Artists.Select(a => a.Name).Should().Equal("Lead Artist", "First Guest");
        album.Tracks[1].Artists.Select(a => a.Name).Should().Equal("Lead Artist", "Second Guest");
    }

    [Fact]
    public void A_guest_listed_first_on_one_song_does_not_turn_the_record_into_a_compilation()
    {
        var album = Classify("/music/Misc/Record",
            Track("/music/Misc/Record/01.mp3", "Solo", "Lead Artist", "Record", track: 1),
            Track("/music/Misc/Record/02.mp3", "Duet", "Guest, Lead Artist", "Record", track: 2)).Albums.Single();
        album.AlbumArtist.Name.Should().Be("Lead Artist");
        album.Tracks[1].Artists.Select(a => a.Name).Should().Equal("Guest", "Lead Artist");
    }

    [Theory]
    [InlineData("North & South")]
    [InlineData("East, West & North")]
    [InlineData("ABC/XYZ")]
    [InlineData("Bright + Early")]
    [InlineData("Bright and Early")]
    [InlineData("Running With Scissors")]
    public void A_group_name_is_not_a_list_of_solo_artists(string name)
    {
        var album = Classify("/music/Group/Record",
            Track("/music/Group/Record/01.mp3", "One", name, "Record", name, 1),
            Track("/music/Group/Record/02.mp3", "Two", name + " & Guest", "Record", name, 2)).Albums.Single();
        album.AlbumArtist.Name.Should().Be(name);
        album.Tracks[0].Artists.Single().Name.Should().Be(name);
        album.Tracks[1].Artists.Select(a => a.Name).Should().Equal(name, "Guest");
    }

    [Fact]
    public void Multiple_ids_disambiguate_a_joined_album_and_track_credit()
    {
        var tags = new MusicTrackTags
        {
            Album = "Record", AlbumArtists = ["Lead & Guest"], Artists = ["Lead & Guest"],
            MusicBrainzAlbumArtistIds = [ArtistMbid, AlbumArtistMbid], MusicBrainzArtistIds = [ArtistMbid, AlbumArtistMbid],
        };
        var album = Classify("/music/Record", new MusicTrackInput("/music/Record/one.flac", tags)).Albums.Single();
        album.AlbumArtist.Name.Should().Be("Lead");
        album.AlbumArtist.MusicBrainzId.Should().Be(ArtistMbid);
        album.Tracks.Single().Artists.Select(a => (a.Name, a.MusicBrainzId)).Should().Equal(("Lead", ArtistMbid), ("Guest", AlbumArtistMbid));
    }

    [Fact]
    public void Missing_tags_fall_back_to_artist_and_album_folders_and_file_names()
    {
        var result = Classify("/music/Artist Name/2015 - Album Name [FLAC]",
            new MusicTrackInput("/music/Artist Name/2015 - Album Name [FLAC]/02 - Second Song.mp3", null),
            new MusicTrackInput("/music/Artist Name/2015 - Album Name [FLAC]/01 - First Song.mp3", new MusicTrackTags()));

        var album = result.Albums.Should().ContainSingle().Subject;
        album.TitleSource.Should().Be(MusicAlbumSource.Folder);
        album.Title.Should().Be("Album Name");
        album.Year.Should().Be(2015);
        album.AlbumArtist.Name.Should().Be("Artist Name");
        album.Tracks.Select(t => (t.Number, t.Title, t.ArtistName)).Should().Equal(
            (1, "First Song", "Artist Name"), (2, "Second Song", "Artist Name"));
    }

    [Theory]
    [InlineData("/music/Artist X - Album Y (2001)", "Artist X", "Album Y", 2001)]
    [InlineData("/music/Artist X/Artist X - Album Y", "Artist X", "Album Y", null)]
    [InlineData("/music/Artist X/[1999] Album Y", "Artist X", "Album Y", 1999)]
    [InlineData("/music/Artist X/Album Y (Deluxe Edition)", "Artist X", "Album Y (Deluxe Edition)", null)]
    [InlineData(@"M:\Music\Artist X\Album Y (2010)", "Artist X", "Album Y", 2010)]
    public void Album_folder_name_forms(string discRoot, string artist, string album, int? year)
    {
        var separator = discRoot.Contains('\\') ? "\\" : "/";
        var result = Classify(discRoot, new MusicTrackInput(discRoot + separator + "03. Third.mp3", null));

        var classified = result.Albums.Single();
        classified.AlbumArtist.Name.Should().Be(artist);
        classified.Title.Should().Be(album);
        classified.Year.Should().Be(year);
        classified.Tracks.Single().Should().Match<MusicTrackClassification>(t => t.Number == 3 && t.Title == "Third");
    }

    [Fact]
    public void Loose_untagged_files_in_a_library_root_are_unknown()
    {
        var album = Classify("/music", new MusicTrackInput("/music/song.mp3", null)).Albums.Single();

        album.Title.Should().Be(MusicFolderClassifier.UnknownAlbumName);
        album.AlbumArtist.Name.Should().Be(MusicFolderClassifier.UnknownArtistName);
    }

    [Fact]
    public void MusicBrainz_tagged_albums_and_artists_use_mb_keys_and_keep_the_local_key()
    {
        var result = Classify("/music/Artist/Album",
            Track("/music/Artist/Album/01.flac", "One", "Artist", "Album", "Artist", 1, year: 2001, release: ReleaseA,
                  recording: Recording, artistId: ArtistMbid, albumArtistId: AlbumArtistMbid),
            Track("/music/Artist/Album/02.flac", "Two", "Artist", "Album", "Artist", 2, year: 2001, release: ReleaseA,
                  artistId: ArtistMbid, albumArtistId: AlbumArtistMbid));

        var album = result.Albums.Single();
        album.IdentityKey.Should().Be("album:mb:" + ReleaseA);
        album.MusicBrainzReleaseId.Should().Be(ReleaseA);
        album.LocalIdentityKey.Should().Be(IdentityKeys.AlbumLocal(IdentityKeys.ArtistName("Artist"), "Album", 2001));
        album.AlbumArtist.Key.Should().Be("artist:mb:" + AlbumArtistMbid);
        album.AlbumArtist.NameKey.Should().Be(IdentityKeys.ArtistName("Artist"));
        album.Tracks[0].Identity.MusicBrainzRecordingId.Should().Be(Recording);
        album.Tracks[0].Artists.Single().Key.Should().Be("artist:mb:" + ArtistMbid);
    }

    [Fact]
    public void Different_release_ids_under_one_album_tag_are_split()
    {
        var result = Classify("/music/Artist/Greatest Hits",
            Track("/music/Artist/Greatest Hits/01.flac", "One", "Artist", "Greatest Hits", "Artist", 1, release: ReleaseA),
            Track("/music/Artist/Greatest Hits/02.flac", "Two", "Artist", "Greatest Hits", "Artist", 2, release: ReleaseA),
            Track("/music/Artist/Greatest Hits/b01.flac", "Uno", "Artist", "Greatest Hits", "Artist", 1, release: ReleaseB),
            Track("/music/Artist/Greatest Hits/03.flac", "Three", "Artist", "Greatest Hits", "Artist", 3));

        result.Albums.Should().HaveCount(2);
        result.Albums.Select(a => a.IdentityKey).Should().BeEquivalentTo(["album:mb:" + ReleaseA, "album:mb:" + ReleaseB]);
        result.Albums.Single(a => a.MusicBrainzReleaseId == ReleaseA).Tracks.Should().HaveCount(3);
    }

    [Fact]
    public void Different_album_tags_in_one_folder_are_separate_albums_and_untagged_files_join_a_single_album()
    {
        var two = Classify("/music/Artist/Singles",
            Track("/music/Artist/Singles/a.mp3", "A", "Artist", "Single A", track: 1),
            Track("/music/Artist/Singles/b.mp3", "B", "Artist", "Single B", track: 1));
        two.Albums.Select(a => a.Title).Should().Equal("Single A", "Single B");

        var joined = Classify("/music/Artist/Album",
            Track("/music/Artist/Album/01 - One.mp3", "One", "Artist", "Album", track: 1),
            new MusicTrackInput("/music/Artist/Album/02 - Two.mp3", null));
        joined.Albums.Should().ContainSingle().Which.Tracks.Select(t => t.Title).Should().Equal("One", "Two");
    }

    [Fact]
    public void Album_year_is_the_most_common_track_year_with_ties_going_to_the_earliest()
    {
        var result = Classify("/music/A/B",
            Track("/music/A/B/1.mp3", "1", "A", "B", track: 1, year: 2005),
            Track("/music/A/B/2.mp3", "2", "A", "B", track: 2, year: 2001),
            Track("/music/A/B/3.mp3", "3", "A", "B", track: 3, year: 2005),
            Track("/music/A/B/4.mp3", "4", "A", "B", track: 4, year: 2001),
            Track("/music/A/B/5.mp3", "5", "A", "B", track: 5));

        result.Albums.Single().Year.Should().Be(2001);
    }

    /******************************************************************
     *  [snacks] outputs, determinism, covers
     ******************************************************************/

    [Fact]
    public void A_snacks_music_output_is_a_version_of_the_same_track()
    {
        var withTags = Classify("/music/Artist/Album",
            Track("/music/Artist/Album/05 - Song.flac", "Song", "Artist", "Album", track: 5),
            Track("/music/Artist/Album/05 - Song [snacks].m4a", "Song", "Artist", "Album", track: 5));
        var tagless = Classify("/music/Artist/Album",
            Track("/music/Artist/Album/05 - Song.flac", "Proper Title", "Artist", "Album", track: 5, disc: 2),
            new MusicTrackInput("/music/Artist/Album/05 - Song [snacks].m4a", null));
        var noTagsAnywhere = Classify("/music/Artist/Album",
            new MusicTrackInput("/music/Artist/Album/05 - Song.flac", null),
            new MusicTrackInput("/music/Artist/Album/05 - Song [snacks].m4a", null));

        foreach (var result in new[] { withTags, tagless, noTagsAnywhere })
        {
            var tracks = result.Albums.Should().ContainSingle().Subject.Tracks;
            tracks.Should().HaveCount(2);
            tracks[1].Identity.Should().Be(tracks[0].Identity);
            tracks.Count(t => t.IsSnacksOutput).Should().Be(1);
        }
        tagless.Albums[0].Tracks[0].Identity.Should().Be(new TrackIdentity(2, 5, "proper title", null));
    }

    [Fact]
    public void Classification_is_independent_of_input_order()
    {
        var tracks = new[]
        {
            Track("/music/Mix/Road Trip/01.mp3", "One", "Singer One", "Road Trip", track: 1, year: 2001),
            Track("/music/Mix/Road Trip/02.mp3", "Two", "Singer Two", "Road Trip", track: 2, year: 2002),
            Track("/music/Mix/Road Trip/03.mp3", "Three", "Singer Three", "Road Trip", track: 3, year: 2002),
        };

        var forward = MusicFolderClassifier.ClassifyMusicFolder("/music/Mix/Road Trip", tracks, Roots);
        var reverse = MusicFolderClassifier.ClassifyMusicFolder("/music/Mix/Road Trip", tracks.Reverse().ToArray(), Roots);

        reverse.Should().BeEquivalentTo(forward, options => options.WithStrictOrdering());
    }

    [Fact]
    public void Cover_candidates_rank_folder_images_then_embedded_pictures()
    {
        var result = MusicFolderClassifier.ClassifyMusicFolder("/music/A/B",
            [Track("/music/A/B/Disc 1/01.flac", "One", "A", "B", track: 1, cover: true),
             Track("/music/A/B/Disc 1/02.flac", "Two", "A", "B", track: 2, cover: true)],
            Roots,
            ["/music/A/B/AlbumArtSmall.jpg", "/music/A/B/Folder.PNG", "/music/A/B/notes.txt", "/music/A/B/Disc 1/cover.jpg",
             "/music/A/B/cover.jpg", "/music/A/B/scan-back.jpg", "/music/A/B/AlbumArt_{ABC}_Large.jpg"]);

        result.Albums.Single().CoverCandidates.Select(c => (c.Source, c.Path)).Should().Equal(
            (CoverArtSource.FolderImage, "/music/A/B/cover.jpg"),
            (CoverArtSource.FolderImage, "/music/A/B/Disc 1/cover.jpg"),
            (CoverArtSource.FolderImage, "/music/A/B/Folder.PNG"),
            (CoverArtSource.FolderImage, "/music/A/B/AlbumArt_{ABC}_Large.jpg"),
            (CoverArtSource.EmbeddedPicture, "/music/A/B/Disc 1/01.flac"),
            (CoverArtSource.FolderImage, "/music/A/B/AlbumArtSmall.jpg"));
    }

    [Fact]
    public void Folder_images_are_not_assigned_when_a_folder_holds_several_albums()
    {
        var result = MusicFolderClassifier.ClassifyMusicFolder("/music/A/Singles",
            [Track("/music/A/Singles/a.mp3", "A", "A", "Single A", track: 1), Track("/music/A/Singles/b.mp3", "B", "A", "Single B", track: 1, cover: true)],
            Roots, ["/music/A/Singles/folder.jpg"]);

        result.Albums.Should().OnlyContain(album => album.CoverCandidates.All(c => c.Source == CoverArtSource.EmbeddedPicture));
        result.Albums.Single(a => a.Title == "Single B").CoverCandidates.Should().ContainSingle();
    }

    [Fact]
    public void An_empty_folder_has_no_albums()
        => MusicFolderClassifier.ClassifyMusicFolder("/music/Empty", [], Roots).Albums.Should().BeEmpty();
}
