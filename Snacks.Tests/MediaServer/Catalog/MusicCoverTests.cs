using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;
using Snacks.MediaServer;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Library.Scanning;
using Snacks.Services;
using Snacks.Tests.MediaServer.MediaLibrary;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     Album covers and artist images from music folders: folder images listed outside the gate become the
///     classifier's cover candidates, the best valid one is ingested once and written with its colors, unchanged covers
///     are never re-ingested, junk is never stored, embedded pictures are copied out with the real ffmpeg (skipped
///     without it), the sweep catches up later additions, artists get a 2×2 mosaic, and locked items keep their artwork.
///     Track files are the fake probe's JSON documents; names are synthetic.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class MusicCoverTests
{
    [Fact]
    public async Task A_folder_image_becomes_the_album_and_artist_artwork_and_is_not_ingested_again_while_unchanged()
    {
        using var h = new MusicCoverHarness();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        var dawn = h.Library.Write("music/Test Band/2019 - First Light/01 - Dawn.flac", Track("Dawn", 1, "First Light", "Test Band", 2019));
        h.Library.Write("music/Test Band/2019 - First Light/02 - Noon.flac", Track("Noon", 2, "First Light", "Test Band", 2019));
        var folderJpg = h.Library.PathOf("music/Test Band/2019 - First Light/folder.jpg");
        var cover = TestImages.Solid(700, 700, new SKColor(180, 40, 60));
        await File.WriteAllBytesAsync(folderJpg, cover);

        await h.Library.ScanAndProbeAsync(library);

        var album = (await h.Library.ItemsAsync(CatalogItemType.Album)).Single();
        album.PosterKey.Should().Be(ArtworkKeys.Compute(cover));
        album.ThumbKey.Should().Be(album.PosterKey);
        album.ColorsJson.Should().Be(h.Store.GetInfo(album.PosterKey!)!.Colors!.ToJson());
        var artist = (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single();
        artist.PosterKey.Should().Be(album.PosterKey, "one album cover is the artist image");
        h.Counting.Ingests.Should().Be(1);
        (await h.Store.OpenVariantAsync(album.PosterKey!, 185, CancellationToken.None))!.Stream.Dispose();

        await h.Library.Probes.ClassifyMusicFoldersAsync([(library, dawn)], CancellationToken.None);
        h.Counting.Ingests.Should().Be(1, "an unchanged folder image is recognized by its hash, without an ingest");

        var replacement = TestImages.Solid(700, 700, new SKColor(30, 150, 70));
        await File.WriteAllBytesAsync(folderJpg, replacement);
        await h.Library.Probes.ClassifyMusicFoldersAsync([(library, dawn)], CancellationToken.None);

        (await h.Library.ItemAsync(album.Id)).PosterKey.Should().Be(ArtworkKeys.Compute(replacement));
        (await h.Library.ItemAsync(artist.Id)).PosterKey.Should().Be(ArtworkKeys.Compute(replacement));
        h.Counting.Ingests.Should().Be(2);
    }

    [Fact]
    public async Task Junk_candidates_are_skipped_never_stored_and_not_read_again_while_unchanged()
    {
        using var h = new MusicCoverHarness();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        var track = h.Library.Write("music/Quiet Co/Static/01 - Hiss.flac", Track("Hiss", 1, "Static", "Quiet Co", 2001));
        await File.WriteAllTextAsync(h.Library.PathOf("music/Quiet Co/Static/cover.jpg"), "<html>not a picture</html>");   // ranks first
        await File.WriteAllBytesAsync(h.Library.PathOf("music/Quiet Co/Static/AlbumArtSmall.jpg"), TestImages.Svg());     // ranks after folder
        var folder = TestImages.Solid(300, 300, SKColors.SteelBlue, SKEncodedImageFormat.Png);
        await File.WriteAllBytesAsync(h.Library.PathOf("music/Quiet Co/Static/folder.png"), folder);

        await h.Library.ScanAndProbeAsync(library);

        (await h.Library.ItemsAsync(CatalogItemType.Album)).Single().PosterKey.Should().Be(ArtworkKeys.Compute(folder));
        h.Store.GetInfo(ArtworkKeys.Compute(await File.ReadAllBytesAsync(h.Library.PathOf("music/Quiet Co/Static/cover.jpg")))).Should().BeNull();
        h.Counting.Ingests.Should().Be(2, "the junk cover.jpg was offered once and refused, then folder.png was stored");

        await h.Library.Probes.ClassifyMusicFoldersAsync([(library, track)], CancellationToken.None);
        h.Counting.Ingests.Should().Be(2, "a refused file is remembered until it changes; the stored one matches by hash");
    }

    [Fact]
    public async Task The_sweep_gives_a_cover_to_an_album_whose_folder_image_appeared_later()
    {
        using var h = new MusicCoverHarness();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Late Art/Debut/01 - One.flac", Track("One", 1, "Debut", "Late Art", 2010));
        await h.Library.ScanAndProbeAsync(library);
        var album = (await h.Library.ItemsAsync(CatalogItemType.Album)).Single();
        album.PosterKey.Should().BeNull();

        var cover = TestImages.Solid(400, 400, SKColors.Coral);
        await File.WriteAllBytesAsync(h.Library.PathOf("music/Late Art/Debut/Cover.JPG"), cover);
        await h.Covers.SweepAsync(CancellationToken.None);

        (await h.Library.ItemAsync(album.Id)).PosterKey.Should().Be(ArtworkKeys.Compute(cover));
        (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single().PosterKey.Should().Be(ArtworkKeys.Compute(cover));

        var ingests = h.Counting.Ingests;
        await h.Covers.SweepAsync(CancellationToken.None);
        h.Counting.Ingests.Should().Be(ingests, "a second sweep finds nothing to do");
    }

    [Fact]
    public async Task Cover_changes_are_published_after_the_gate_is_released()
    {
        using var h = new MusicCoverHarness();
        var gate = h.Library.Services.GetRequiredService<LibraryMutationGate>();
        var notifier = h.Library.Services.GetRequiredService<LibraryChangeNotifier>();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Gate Band/2020 - Open Door/01 - One.flac", Track("One", 1, "Open Door", "Gate Band", 2020));
        await h.Library.ScanAndProbeAsync(library);
        await File.WriteAllBytesAsync(h.Library.PathOf("music/Gate Band/2020 - Open Door/folder.jpg"), TestImages.Solid(400, 400, SKColors.Teal));
        int published = 0, publishedUnderGate = 0;
        void OnChanged(LibraryChange change)
        {
            Interlocked.Increment(ref published);
            if (gate.IsHeld) Interlocked.Increment(ref publishedUnderGate);
        }

        notifier.Changed += OnChanged;
        try
        {
            await h.Covers.SweepAsync(CancellationToken.None);
        }
        finally
        {
            notifier.Changed -= OnChanged;
        }

        (await h.Library.ItemsAsync(CatalogItemType.Album)).Single().PosterKey.Should().NotBeNull();
        published.Should().BeGreaterThan(0);
        publishedUnderGate.Should().Be(0, "subscribers run synchronously: publishing under the gate would stretch it (or deadlock one that takes it)");
    }

    [Fact]
    public async Task A_FIFO_named_like_a_cover_is_never_opened_so_the_cover_hand_off_never_blocks()
    {
        if (OperatingSystem.IsWindows()) return; // no FIFOs there
        using var h = new MusicCoverHarness();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        h.Library.Write("music/Pipe Band/Valve/01 - Drip.flac", Track("Drip", 1, "Valve", "Pipe Band", 2012));
        var fifo = h.Library.PathOf("music/Pipe Band/Valve/cover.jpg");   // ranks before folder.png
        using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", [fifo])!)
            await mkfifo.WaitForExitAsync();
        File.Exists(fifo).Should().BeTrue();
        var folder = TestImages.Solid(300, 300, SKColors.Plum, SKEncodedImageFormat.Png);
        await File.WriteAllBytesAsync(h.Library.PathOf("music/Pipe Band/Valve/folder.png"), folder);

        var scan = h.Library.ScanAndProbeAsync(library);
        try
        {
            await scan.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            // Had the FIFO been opened, a writer releases the blocked reader (so a failing run does not hang the suite).
            if (!scan.IsCompleted)
                await using (new FileStream(fifo, FileMode.Open, FileAccess.Write)) { }
        }

        (await h.Library.ItemsAsync(CatalogItemType.Album)).Single().PosterKey.Should().Be(ArtworkKeys.Compute(folder));
    }

    [Fact]
    public async Task An_artist_with_four_covered_albums_gets_a_mosaic_led_by_the_newest()
    {
        using var h = new MusicCoverHarness();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        var colors = new[] { SKColors.Red, SKColors.Lime, SKColors.Blue, SKColors.Yellow };
        var keys = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var year = 2001 + i;
            h.Library.Write($"music/Mosaic Band/{year} - Record {i}/01 - Song.flac", Track($"Song {i}", 1, $"Record {i}", "Mosaic Band", year));
            var bytes = TestImages.Solid(500, 500, colors[i]);
            await File.WriteAllBytesAsync(h.Library.PathOf($"music/Mosaic Band/{year} - Record {i}/folder.jpg"), bytes);
            keys.Add(ArtworkKeys.Compute(bytes));
        }

        await h.Library.ScanAndProbeAsync(library);

        var artist = (await h.Library.ItemsAsync(CatalogItemType.Artist)).Single();
        artist.PosterKey.Should().NotBeNull();
        keys.Should().NotContain(artist.PosterKey!);
        artist.ThumbKey.Should().Be(artist.PosterKey);
        using var mosaic = TestImages.Decode(await File.ReadAllBytesAsync(ArtworkStore.OriginalPath(h.Store.RootDirectory, artist.PosterKey!)));
        var topLeft = mosaic.GetPixel(250, 250);
        (topLeft.Red > 200 && topLeft.Green > 200 && topLeft.Blue < 80).Should().BeTrue("the newest album (2004, yellow) leads");
    }

    [Fact]
    public async Task A_locked_album_keeps_its_artwork()
    {
        using var h = new MusicCoverHarness();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        var track = h.Library.Write("music/Fixed/Pinned/01 - Hold.flac", Track("Hold", 1, "Pinned", "Fixed", 1999));
        var folderJpg = h.Library.PathOf("music/Fixed/Pinned/folder.jpg");
        await File.WriteAllBytesAsync(folderJpg, TestImages.Solid(300, 300, SKColors.Olive));
        await h.Library.ScanAndProbeAsync(library);
        var album = (await h.Library.ItemsAsync(CatalogItemType.Album)).Single();
        await using (var db = h.Library.Db())
            await db.CatalogItems.Where(i => i.Id == album.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.MatchLocked, true));

        await File.WriteAllBytesAsync(folderJpg, TestImages.Solid(300, 300, SKColors.Indigo));
        await h.Library.Probes.ClassifyMusicFoldersAsync([(library, track)], CancellationToken.None);

        (await h.Library.ItemAsync(album.Id)).PosterKey.Should().Be(album.PosterKey);
    }

    [FfmpegFact]
    public async Task An_embedded_picture_is_copied_out_byte_for_byte_when_the_folder_has_no_image()
    {
        using var h = new MusicCoverHarness();
        h.Library.Probe.Delegate = new FfprobeMediaProbe(new FfprobeService());
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        var picture = TestImages.Solid(64, 64, SKColors.Crimson, SKEncodedImageFormat.Png);
        var album = h.Library.PathOf("music/Pic Band/Inside");
        Directory.CreateDirectory(album);
        var source = Path.Combine(h.Library.WorkDir, "embedded.png");
        await File.WriteAllBytesAsync(source, picture);
        var track = Path.Combine(album, "01 - Inner.flac");
        FfmpegTestSupport.Run(["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-i", source,
                               "-map", "0:a", "-map", "1:v", "-c:a", "flac", "-c:v", "copy", "-disposition:v", "attached_pic",
                               "-metadata", "title=Inner", "-metadata", "artist=Pic Band", "-metadata", "album=Inside", "-metadata", "track=1", track]);
        File.SetLastWriteTimeUtc(track, DateTime.UtcNow.AddHours(-1));

        await h.Library.ScanAndProbeAsync(library);

        var item = (await h.Library.ItemsAsync(CatalogItemType.Album)).Single();
        item.PosterKey.Should().Be(ArtworkKeys.Compute(picture), "the embedded PNG is stream-copied, not re-encoded");
        (await h.Library.FileAsync("music/Pic Band/Inside/01 - Inner.flac")).MusicTagsJson.Should().Contain("\"hasEmbeddedCover\":true");
    }

    [FfmpegFact]
    public async Task The_extractor_returns_the_exact_picture_or_nothing()
    {
        using var directory = new TempDirectory();
        var jpeg = TestImages.Solid(48, 48, SKColors.Navy);
        var source = Path.Combine(directory.Path, "cover.jpg");
        await File.WriteAllBytesAsync(source, jpeg);
        var withPicture = Path.Combine(directory.Path, "tagged.mp3");
        FfmpegTestSupport.Run(["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "sine=duration=1", "-i", source,
                               "-map", "0:a", "-map", "1:v", "-c:a", "libmp3lame", "-c:v", "copy", "-id3v2_version", "3",
                               "-disposition:v", "attached_pic", withPicture]);
        var plain = Path.Combine(directory.Path, "plain.flac");
        FfmpegTestSupport.Run(["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "sine=duration=1", plain]);
        var extractor = new EmbeddedCoverExtractor();

        (await extractor.ExtractAsync(withPicture, CancellationToken.None)).Should().Equal(jpeg);
        (await extractor.ExtractAsync(plain, CancellationToken.None)).Should().BeNull();
        (await extractor.ExtractAsync(Path.Combine(directory.Path, "missing.mp3"), CancellationToken.None)).Should().BeNull();
        (await extractor.ExtractAsync("relative.mp3", CancellationToken.None)).Should().BeNull();
        (await new EmbeddedCoverExtractor(new Snacks.Tests.MediaServer.Playback.TestPlaybackBinaries { Ffmpeg = Path.Combine(directory.Path, "no-ffmpeg-here") }).ExtractAsync(withPicture, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public void Folder_listing_returns_images_of_the_disc_root_and_its_disc_folders_only()
    {
        using var directory = new TempDirectory();
        var root = Path.Combine(directory.Path, "Album");
        foreach (var file in new[] { "cover.jpg", "Back.PNG", "art.webp", ".hidden.jpg", "notes.txt", "01 - a.flac", "CD1/folder.png", "Disc 2/front.jpeg",
                                     "Scans/booklet.jpg", ".AppleDouble/cover.jpg" })
        {
            var path = Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
        if (!OperatingSystem.IsWindows())
            File.CreateSymbolicLink(Path.Combine(root, "linked.jpg"), Path.Combine(root, "cover.jpg"));

        var images = LibraryEnumerator.ListMusicFolderImages(root).Select(p => Path.GetRelativePath(root, p).Replace('\\', '/')).ToList();

        images.Should().BeEquivalentTo(["cover.jpg", "Back.PNG", "art.webp", "CD1/folder.png", "Disc 2/front.jpeg"]);
        LibraryEnumerator.ListMusicFolderImages(Path.Combine(directory.Path, "missing")).Should().BeEmpty();
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static FakeMedia Track(string title, int number, string album, string artist, int year)
        => new() { Duration = 200, Tags = new MusicTrackTags { Title = title, Track = number, Album = album, Artists = [artist], Year = year } };

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("snacks-covers-").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { /* best effort */ }
        }
    }
}

/// <summary> The library pipeline plus the artwork registration, with an ingest-counting store. </summary>
internal sealed class MusicCoverHarness : IDisposable
{
    public MusicCoverHarness()
    {
        Library = new LibraryHarness(configure: services =>
        {
            services.TryAddSingleton<MediaServerPaths>();
            services.AddMediaArtwork();
            services.Replace(ServiceDescriptor.Singleton<IArtworkStore>(sp => new CountingArtworkStore(sp.GetRequiredService<ArtworkStore>())));
        });
    }

    public LibraryHarness Library { get; }

    public ArtworkStore Store => Library.Services.GetRequiredService<ArtworkStore>();

    public CountingArtworkStore Counting => (CountingArtworkStore)Library.Services.GetRequiredService<IArtworkStore>();

    public MusicCoverService Covers => Library.Services.GetRequiredService<MusicCoverService>();

    public void Dispose() => Library.Dispose();
}
