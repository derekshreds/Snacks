using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     The contract <c>Version</c> built from stored probe facts (labels, codec/HDR names, audio/subtitle tracks,
///     chapters) and multi-episode files end to end (the shared file listed on both episodes, NextUp skipping the
///     episode the watched file already covered).
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class VersionViewTests
{
    private static LibraryFile ProbedFile() => new()
    {
        Id = 41, Path = "/media/Synthetic Movie (2020)/Synthetic Movie (2020) {edition-Extended}.mkv", Kind = LibraryFileKind.Video,
        Container = "matroska", DurationSeconds = 7322.5, Size = 23_400_000_000, Bitrate = 18_600_000, VideoCodec = "hevc", VideoProfile = "Main 10",
        Width = 3840, Height = 1600, BitDepth = 10, FrameRate = 23.976, HdrFormat = HdrFormat.Hdr10, Edition = "Extended",
        AudioStreamsJson = StoredJson.SerializeList(new List<StoredAudioStream>
        {
            new() { Index = 1, Codec = "eac3", Channels = 6, Language = "eng", Title = "English 5.1", Default = true, Profile = "Dolby Digital Plus" },
            new() { Index = 2, Codec = "aac", Channels = 2, Language = "fre", Title = "Commentary" },
        }),
        SubtitleStreamsJson = StoredJson.SerializeList(new List<StoredSubtitleStream>
        {
            new() { Id = "e3", Source = "embedded", Index = 3, Codec = "subrip", Language = "eng", Title = "English", Default = false },
            new() { Id = "s1a2b3c4", Source = "sidecar", File = "Synthetic Movie (2020).fr.forced.sup", Codec = "pgs", Language = "fre", Forced = true, ImageBased = true },
        }),
        ChaptersJson = StoredJson.SerializeList(new List<StoredChapter> { new(0, 92.5, "Opening"), new(92.5, 7322.5, "Main") }),
    };

    [Fact]
    public void A_probed_video_file_maps_to_the_contract_version()
    {
        var view = VersionViews.View(ProbedFile(), null);
        view.Label.Should().Be("Extended · 4K HDR10 · HEVC · EAC3 5.1");
        view.Edition.Should().Be("Extended");
        view.Container.Should().Be("matroska");
        view.SizeBytes.Should().Be(23_400_000_000);
        view.Video.Should().Be(new VideoFactsView("hevc", "Main 10", 3840, 1600, 10, 23.976, "hdr10"));
        view.Audio.Should().Equal(new AudioStreamView(1, "eac3", 6, "eng", "English 5.1", true), new AudioStreamView(2, "aac", 2, "fre", "Commentary", false));
        view.Subtitles.Should().Equal(
            new SubtitleTrackView("e3", "embedded", "subrip", "eng", "English", false, false, false),
            new SubtitleTrackView("s1a2b3c4", "sidecar", "pgs", "fre", null, true, false, true));
        view.Episodes.Should().BeNull();
        view.Playable.Should().BeTrue();
        view.UnplayableReason.Should().BeNull();
        VersionViews.Chapters(ProbedFile()).Should().Equal(new ChapterView(0, 92.5, "Opening"), new ChapterView(92.5, 7322.5, "Main"));
    }

    [Theory]
    [InlineData(HdrFormat.None, null)]
    [InlineData(HdrFormat.Hdr10Plus, "hdr10plus")]
    [InlineData(HdrFormat.Hlg, "hlg")]
    [InlineData(HdrFormat.DolbyVision, "dolbyvision")]
    public void Hdr_names_are_the_stored_lower_case_formats(HdrFormat format, string? name) => VersionViews.HdrName(format).Should().Be(name);

    [Fact]
    public void Missing_files_and_audio_files_are_labelled_and_flagged()
    {
        var missing = ProbedFile();
        missing.MissingSince = DateTime.UtcNow;
        missing.Edition = null;
        missing.Width = 1920;
        missing.Height = 1080;
        missing.HdrFormat = HdrFormat.None;
        var view = VersionViews.View(missing, null);
        view.Playable.Should().BeFalse();
        view.UnplayableReason.Should().Be("media_unavailable");
        view.Label.Should().Be("1080p · HEVC · EAC3 5.1");

        var audio = new LibraryFile
        {
            Id = 7, Kind = LibraryFileKind.Audio, Container = "flac", Size = 30_000_000,
            AudioStreamsJson = StoredJson.SerializeList(new List<StoredAudioStream> { new() { Index = 0, Codec = "flac", Channels = 2 } }),
        };
        var track = VersionViews.View(audio, null);
        track.Label.Should().Be("FLAC 2.0");
        track.Video.Should().BeNull();
    }

    [Fact]
    public async Task A_multi_episode_file_is_listed_on_both_episodes_and_next_up_skips_its_second_episode()
    {
        await using var h = await BrowseHarness.StartAsync();
        var show     = h.Catalog.OfType(CatalogItemType.Show).First(s => s.RatingRank == 0);
        var episodes = h.Catalog.OfType(CatalogItemType.Episode).Where(e => e.GrandparentId == show.Id).ToList();
        var shared   = h.Catalog.FileOf[episodes[0].Id];
        await using (var db = h.Db())
        {
            db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = episodes[1].Id, LibraryFileId = shared });
            await db.SaveChangesAsync();
            await db.CatalogItems.Where(i => i.Id == episodes[1].Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.DefaultFileId, shared));
        }

        var first = await h.JsonAsync(h.Adult, $"items/{episodes[0].Id}");
        var listed = first["versions"]![0]!["episodes"]!.AsArray().Select(e => (e!["id"]!.GetValue<int>(), e["index"]!.GetValue<int>()));
        listed.Should().Equal((episodes[0].Id, 1), (episodes[1].Id, 2));
        (await h.JsonAsync(h.Adult, $"items/{episodes[1].Id}"))["versions"]!.AsArray().Select(v => v!["id"]!.GetValue<int>()).Should().Contain(shared);
        (await h.JsonAsync(h.Adult, $"items/{episodes[2].Id}"))["versions"]![0]!["episodes"].Should().BeNull();

        var change = await h.MutateAsync(h.Adult, HttpMethod.Put, $"items/{episodes[0].Id}/state", new { completed = true });
        change["nextEpisode"]!["id"]!.GetValue<int>().Should().Be(episodes[2].Id, "episode 2 was in the file just watched");
        (await h.JsonAsync(h.Adult, $"items/{show.Id}"))["nextEpisode"]!["id"]!.GetValue<int>().Should().Be(episodes[2].Id);
    }
}
