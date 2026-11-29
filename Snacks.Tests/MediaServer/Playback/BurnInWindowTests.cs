using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.Services;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     A burn-in chunk made before the whole PGS track was extracted (a whole-file demux: ≈ 2.5 s for a 4 GB file
///     here, minutes on a slow share) reads a seeked window of the track instead — the same chunk file as from the whole track
///     when the window holds the caption's epoch; a window that begins inside an epoch drops that epoch's updates and starts
///     from a clear screen.
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class BurnInWindowTests(PlaybackTestMedia media)
{
    private static readonly BurnInSubtitle Track = new() { Id = "e2", StreamIndex = 2 };

    [FfmpegFact]
    public async Task A_chunk_made_before_the_whole_track_reads_a_window_and_writes_the_same_file_as_the_whole_track()
    {
        var input = media.Input("pgs.mkv");
        var windowed = new BurnInSubtitleSource(new VttService(new VttOptions(), () => media.NewDirectory("window-metadata"))) { WholeTrackGrace = TimeSpan.Zero };
        // One metadata directory for the whole-track source: a factory that made a new directory per call would start a
        // second extraction on each chunk, so on a loaded host the chunk could outrun it and read a window.
        // The windowed source keeps its directory per call on purpose: it must never find a finished whole track.
        var wholeDirectory = media.NewDirectory("whole-metadata");
        var wholeSubtitles = new VttService(new VttOptions(), () => wholeDirectory);
        await wholeSubtitles.GetImageTrackAsync(input, Track, CancellationToken.None);
        var whole = new BurnInSubtitleSource(wholeSubtitles);

        // Inside the 8–12 s caption (its epoch start is in the window), and a chunk starting with nothing on screen.
        foreach (var (from, to) in new[] { (9.0, 13.5), (13.0, 16.5) })
        {
            var a = await windowed.PrepareChunkAsync(input, Track, from, to, media.NewDirectory("window-scratch"), "w" + from, CancellationToken.None);
            var b = await whole.PrepareChunkAsync(input, Track, from, to, media.NewDirectory("whole-scratch"), "f" + from, CancellationToken.None);
            a.OffsetSeconds.Should().Be(b.OffsetSeconds);
            File.ReadAllBytes(a.Path).Should().Equal(File.ReadAllBytes(b.Path), $"the window holds everything the chunk from {from} s needs");
            Directory.GetFiles(Path.GetDirectoryName(a.Path)!, "*.window.*").Should().BeEmpty("the window file is removed");
        }
        windowed.WindowChunks.Should().Be(2, "both chunks were made before the whole track was there");
        whole.WindowChunks.Should().Be(0, "the whole track was ready");
    }

    [FfmpegFact]
    public async Task A_window_that_begins_inside_an_epoch_drops_its_updates_and_starts_from_a_clear_screen()
    {
        // A 1 s lead from 12.5 s reads from the keyframe at 10 s: the 12 s clear (a normal-state update of the epoch that began
        // at 8 s) is in the window, its epoch start is not.
        var input = media.Input("pgs.mkv");
        var source = new BurnInSubtitleSource(new VttService(new VttOptions { ImageWindowLeadSeconds = 1 }, () => media.NewDirectory("lead-metadata")))
        {
            WholeTrackGrace = TimeSpan.Zero,
        };
        var chunk = await source.PrepareChunkAsync(input, Track, 12.5, 16.5, media.NewDirectory("lead-scratch"), "lead", CancellationToken.None);
        source.WindowChunks.Should().Be(1);
        await using var stream = File.OpenRead(chunk.Path);
        var sets = PgsDisplaySets.Index(stream).Sets;
        sets[0].State.Should().Be(PgsCompositionState.EpochStart, "the chunk starts from a synthesized clear screen, not an orphaned update");
        sets[0].Objects.Should().Be(0);
        sets.Should().Contain(s => s.State == PgsCompositionState.EpochStart && s.Objects > 0
                                   && Math.Abs(s.Pts / (double)PgsDisplaySets.Clock + chunk.OffsetSeconds - 15) < 0.01, "the 15 s caption follows on time");
    }

    private static Func<string> Fixed(string directory) => () => directory;

    // A window that drops nothing but holds no epoch start at or before the chunk is trusted only as the longest window.
    [FfmpegFact]
    public async Task A_window_that_drops_nothing_but_starts_after_the_chunk_is_not_trusted_unless_it_is_the_longest()
    {
        // pgs-epochclear.mkv: the 8–12 s caption's clear is an epoch start with no objects. A chunk at 11.5 s with a 1 s lead
        // reads from the 10 s keyframe: the 12 s clear (and later sets) only — nothing dropped, no epoch start at or before the
        // chunk. Trusting it (as if every window were the longest) would cache the chunk without the caption.
        var input = media.Input("pgs-epochclear.mkv");
        var vtt = new VttService(new VttOptions { ImageWindowLeadSeconds = 1, ImageWindowRetryLeadSeconds = 6 }, Fixed(media.NewDirectory("longest-window-metadata")));

        // The scenario is the "dropped nothing" branch: the 1 s window's first set is that epoch-start clear.
        var probe = Path.Combine(media.NewDirectory("longest-window-probe"), "window.sup");
        (await vtt.ExtractImageWindowAsync(input, Track, 11.5, 13.5, probe, CancellationToken.None, 1)).Should().BeTrue();
        PgsIndex window;
        await using (var stream = File.OpenRead(probe)) window = PgsDisplaySets.Index(stream);
        window.Sets.Should().NotBeEmpty();
        window.Sets[0].State.Should().Be(PgsCompositionState.EpochStart);
        window.Sets[0].Objects.Should().Be(0);
        window.Sets[0].Pts.Should().BeGreaterThan(PgsDisplaySets.Ticks(11.5), "no epoch start at or before the chunk's first frame");
        PgsDisplaySets.FromFirstEpoch(window).Sets.Count.Should().Be(window.Sets.Count, "the window drops nothing");

        var source = new BurnInSubtitleSource(vtt) { WholeTrackGrace = TimeSpan.Zero };
        var chunk = await source.PrepareChunkAsync(input, Track, 11.5, 13.5, media.NewDirectory("longest-window-scratch"), "longest-window", CancellationToken.None);
        await using (var stream = File.OpenRead(chunk.Path))
        {
            var sets = PgsDisplaySets.Index(stream).Sets;
            sets.Should().NotBeEmpty();
            sets[0].Objects.Should().Be(1, "the caption on screen at 11.5 s is in the chunk's first display set");
        }
        source.WindowsRefused.Should().Be(1, "the 1 s window is not the longest: it does not define the screen");
        source.WindowChunks.Should().Be(1, "the 6 s window holds the 8 s epoch start");
    }

    /******************************************************************
     *  Windows that do not define the screen
     ******************************************************************/

    [FfmpegFact]
    public async Task A_window_chunk_inside_a_caption_whose_epoch_began_before_the_window_is_never_written_without_the_caption()
    {
        // A cold seek 35 s into a caption before the whole track is extracted reads a window without the epoch start; were its
        // normal-state sets dropped, the chunk would start from a clear screen and its segments would be cached under the burned
        // key without the caption for every later viewer. pgs.mkv's caption runs 8–12 s: a chunk at 11.5 s with a 1 s lead reads
        // from the 10 s keyframe — the 12 s clear but not the 8 s start.
        var input = media.Input("pgs.mkv");
        foreach (var (retryLead, label) in new[] { (1.5, "still inside the epoch: waits for the whole track"), (6.0, "a longer window holds the epoch start") })
        {
            var source = new BurnInSubtitleSource(new VttService(new VttOptions { ImageWindowLeadSeconds = 1, ImageWindowRetryLeadSeconds = retryLead },
                                                                 Fixed(media.NewDirectory("epoch-window-metadata")))) { WholeTrackGrace = TimeSpan.Zero };
            var chunk = await source.PrepareChunkAsync(input, Track, 11.5, 13.5, media.NewDirectory("epoch-window-scratch"), "epoch-window", CancellationToken.None);
            await using var stream = File.OpenRead(chunk.Path);
            var sets = PgsDisplaySets.Index(stream).Sets;
            sets[0].Objects.Should().Be(1, $"{label}: the caption on screen at 11.5 s is in the chunk's first display set");
            source.WindowsRefused.Should().BeGreaterThan(0, "the 1 s window began inside the epoch");
            source.WindowChunks.Should().Be(retryLead > 3 ? 1 : 0);
        }
    }
}
