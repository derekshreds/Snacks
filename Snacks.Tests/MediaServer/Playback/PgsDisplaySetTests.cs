using System.Buffers.Binary;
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
///     The PGS display-set index and the per-chunk writer: parse and round trip, the
///     state at a chunk's first frame carried from its epoch start (palette updates and acquisition points), an empty start,
///     times relative to the chunk's offset with the 0.5 ms lead, 32-bit wraps, malformed files.
/// </summary>
public sealed class PgsDisplaySetTests
{
    private static readonly (int X, int Y, int W, int H) Box = (640, 900, 640, 100);

    private static PgsIndex Index(byte[] sup, double expected = 0) => PgsDisplaySets.Index(new MemoryStream(sup), expected);

    private static (byte[] Bytes, PgsIndex Index) Chunk(byte[] sup, double from, double to, double offset)
    {
        var source = new MemoryStream(sup);
        var index = PgsDisplaySets.Index(source);
        using var output = new MemoryStream();
        PgsDisplaySets.WriteChunk(source, index, from, to, offset, output);
        var bytes = output.ToArray();
        return (bytes, PgsDisplaySets.Index(new MemoryStream(bytes)));
    }

    private static List<(long Pts, long Dts, byte Type)> Segments(byte[] sup)
    {
        var list = new List<(long, long, byte)>();
        for (var at = 0; at + PgsDisplaySets.HeaderSize <= sup.Length;)
        {
            list.Add((BinaryPrimitives.ReadUInt32BigEndian(sup.AsSpan(at + 2)), BinaryPrimitives.ReadUInt32BigEndian(sup.AsSpan(at + 6)), sup[at + 10]));
            at += PgsDisplaySets.HeaderSize + BinaryPrimitives.ReadUInt16BigEndian(sup.AsSpan(at + 11));
        }
        return list;
    }

    [Fact]
    public void The_index_reads_every_display_set_with_its_time_state_objects_and_canvas()
    {
        var sup = PgsTestFiles.BoxEvents(1920, 1080, Box, (2, 5), (8, 12), (15, 18), (24, 27));
        var index = Index(sup);
        index.VideoWidth.Should().Be(1920);
        index.VideoHeight.Should().Be(1080);
        index.Sets.Select(s => s.Pts / 90_000.0).Should().Equal(2, 5, 8, 12, 15, 18, 24, 27);
        index.Sets.Select(s => s.State).Should().Equal(Enumerable.Range(0, 8).Select(i => i % 2 == 0 ? PgsCompositionState.EpochStart : PgsCompositionState.Normal));
        index.Sets.Select(s => s.Objects).Should().Equal(1, 0, 1, 0, 1, 0, 1, 0);
        index.Sets.Sum(s => s.Length).Should().Be(sup.Length, "the sets tile the file");
        index.Sets[0].Offset.Should().Be(0);
    }

    [Fact]
    public void A_chunk_inside_an_event_starts_with_that_event_re_timed_before_its_first_frame()
    {
        var sup = PgsTestFiles.BoxEvents(1920, 1080, Box, (2, 5), (8, 12), (15, 18));
        var index = Index(sup);
        // Chunk [10.5, 13.5) (offset 9): the event 8–12 is on screen at 10.5.
        var (leading, following) = PgsDisplaySets.Window(index, 10.5, 13.5);
        leading.Should().ContainSingle().Which.Should().Be(index.Sets[2]);
        following.Select(s => s.Pts / 90_000.0).Should().Equal(12, 15);          // the clear, and the first set past the end

        var (bytes, chunk) = Chunk(sup, 10.5, 13.5, 9);
        chunk.Sets.Select(s => s.Pts).Should().Equal(
            PgsDisplaySets.Ticks(10.5 - 9) - PgsDisplaySets.StateLead,             // the event, 0.1 s before the first frame
            PgsDisplaySets.Ticks(12 - 9) - PgsDisplaySets.DisplayLead,             // its clear at 12 s, 0.5 ms early
            PgsDisplaySets.Ticks(15 - 9) - PgsDisplaySets.DisplayLead);
        chunk.Sets.Select(s => s.State).Should().Equal(PgsCompositionState.EpochStart, PgsCompositionState.Normal, PgsCompositionState.EpochStart);
        // Payloads are copied byte for byte; only the times change (DTS 0, as pgs.mjs writes them).
        var copied = bytes.AsSpan((int)chunk.Sets[0].Offset, chunk.Sets[0].Length).ToArray();
        var original = sup.AsSpan((int)index.Sets[2].Offset, index.Sets[2].Length).ToArray();
        copied.Length.Should().Be(original.Length);
        for (var at = 0; at < copied.Length;)
        {
            var size = BinaryPrimitives.ReadUInt16BigEndian(copied.AsSpan(at + 11));
            copied.AsSpan(at + 10, 3 + size).SequenceEqual(original.AsSpan(at + 10, 3 + size)).Should().BeTrue();
            at += PgsDisplaySets.HeaderSize + size;
        }
        Segments(bytes).Should().OnlyContain(s => s.Dts == 0);
    }

    [Fact]
    public void A_chunk_with_nothing_on_screen_still_starts_with_a_display_set()
    {
        var sup = PgsTestFiles.BoxEvents(1280, 720, Box, (2, 5), (8, 12));
        // Between events: the epoch that showed and cleared becomes one display set of its final state — nothing shown
        // (the leading state is rebuilt, never replayed set by set).
        var (_, between) = Chunk(sup, 6, 10, 5);
        between.Sets.Select(s => (s.State, s.Objects)).Should().Equal(
            (PgsCompositionState.EpochStart, 0), (PgsCompositionState.EpochStart, 1), (PgsCompositionState.Normal, 0));
        between.Sets[0].Pts.Should().Be(PgsDisplaySets.Ticks(1) - PgsDisplaySets.StateLead);
        between.Sets[1].Pts.Should().Be(PgsDisplaySets.Ticks(3) - PgsDisplaySets.DisplayLead);

        // Before the first display set: a synthesized empty epoch start on the track's canvas.
        var (bytes, before) = Chunk(sup, 0, 1.5, 0);
        before.Sets.Should().HaveCount(2);
        before.Sets[0].Should().Match<PgsDisplaySet>(s => s.State == PgsCompositionState.EpochStart && s.Objects == 0 && s.Pts == 0);
        before.VideoWidth.Should().Be(1280);
        before.VideoHeight.Should().Be(720);
        Segments(bytes).Take(2).Select(s => s.Type).Should().Equal(PgsDisplaySets.CompositionSegment, PgsDisplaySets.EndSegment);
        before.Sets[1].Pts.Should().Be(PgsDisplaySets.Ticks(2) - PgsDisplaySets.DisplayLead, "the first event follows at its own time");
    }

    /// <summary>
    ///     A chunk's file always holds a display set after its read end — the track's next
    ///     one (<see cref="PgsDisplaySets.Window"/>), or past its last one an empty epoch start a second past the read end — so
    ///     the overlay never waits for the file's end, which FFmpeg 7.1 can drop before the first video frame.
    /// </summary>
    [Fact]
    public void A_chunk_past_the_tracks_last_display_set_ends_with_an_empty_one_a_second_past_its_read_end()
    {
        var sup = PgsTestFiles.RawSet(PgsDisplaySets.Ticks(2), PgsCompositionState.EpochStart, 1, palette: true)
            .Concat(PgsTestFiles.RawSet(PgsDisplaySets.Ticks(5), PgsCompositionState.EpochStart, 0, palette: true))
            .ToArray();
        // Followed: the set at 5 s is past the read end of [1, 4.5): nothing added.
        var (_, followed) = Chunk(sup, 1, 4.5, 0);
        followed.Sets.Select(s => s.Pts).Should().Equal(PgsDisplaySets.Ticks(1) - PgsDisplaySets.StateLead,       // the empty start
                                                        PgsDisplaySets.Ticks(2) - PgsDisplaySets.DisplayLead, PgsDisplaySets.Ticks(5) - PgsDisplaySets.DisplayLead);
        // Past the last set: the state, then an empty epoch start a second past the read end (relative to the offset).
        var (_, tail) = Chunk(sup, 6, 9.5, 5);
        tail.Sets.Select(s => (s.Pts, s.Objects)).Should().Equal(
            (PgsDisplaySets.Ticks(1) - PgsDisplaySets.StateLead, 0),
            (PgsDisplaySets.Ticks(10.5 - 5), 0));
        tail.Sets[^1].State.Should().Be(PgsCompositionState.EpochStart);
        // A set within 2 ms of the read end shows up to 0.5 ms before it: no frame after the last one — a sentinel follows.
        var (_, edge) = Chunk(sup, 1, 5.001, 0);
        edge.Sets.Should().HaveCount(4, "the empty start, the sets at 2 and 5 s, the sentinel");
        edge.Sets[^1].Pts.Should().Be(PgsDisplaySets.Ticks(6.001));
    }

    [Fact]
    public void The_state_at_a_chunk_start_is_carried_from_the_last_epoch_start_or_acquisition_point()
    {
        // Real Blu-ray tracks update palettes and compositions within an epoch: an epoch start at 2 s, a palette-only update
        // at 3 s, a composition change at 4 s; an acquisition point at 10 s and a normal update at 11 s.
        var sup = PgsTestFiles.RawSet(PgsDisplaySets.Ticks(2), PgsCompositionState.EpochStart, 1, palette: true)
            .Concat(PgsTestFiles.RawSet(PgsDisplaySets.Ticks(3), PgsCompositionState.Normal, 1, palette: true))
            .Concat(PgsTestFiles.RawSet(PgsDisplaySets.Ticks(4), PgsCompositionState.Normal, 2))
            .Concat(PgsTestFiles.RawSet(PgsDisplaySets.Ticks(10), PgsCompositionState.AcquisitionPoint, 1, palette: true))
            .Concat(PgsTestFiles.RawSet(PgsDisplaySets.Ticks(11), PgsCompositionState.Normal, 1, palette: true))
            .ToArray();
        var index = Index(sup);
        PgsDisplaySets.Window(index, 4.5, 6).Leading.Should().Equal(index.Sets[0], index.Sets[1], index.Sets[2]);
        PgsDisplaySets.Window(index, 3.5, 6).Leading.Should().Equal(index.Sets[0], index.Sets[1]);
        PgsDisplaySets.Window(index, 11.5, 13).Leading.Should().Equal(new[] { index.Sets[3], index.Sets[4] }, "an acquisition point carries everything it shows");
        PgsDisplaySets.Window(index, 10, 13).Leading.Should().Equal(new[] { index.Sets[3] }, "a set exactly at the first frame is part of its state");
        // The chunk's file carries that state as ONE display set (an epoch start of the last composition),
        // then the acquisition point at 10 s at its own time.
        var (_, chunk) = Chunk(sup, 4.5, 6, 3);
        chunk.Sets.Select(s => s.State).Should().Equal(PgsCompositionState.EpochStart, PgsCompositionState.AcquisitionPoint);
        chunk.Sets[0].Objects.Should().Be(2, "the last composition (4 s) shows two objects");
        chunk.Sets[0].Pts.Should().Be(PgsDisplaySets.Ticks(1.5) - PgsDisplaySets.StateLead);
    }

    [Fact]
    public void Times_wrap_past_thirty_two_bits_and_chunks_are_written_relative_to_their_offset()
    {
        // A DVR clock near 13.25 h: the 32-bit 90 kHz PTS wraps between two events.
        const long nearWrap = (1L << 32) - PgsDisplaySets.Clock;            // 1 s before the wrap
        var sup = PgsTestFiles.RawSet(nearWrap, PgsCompositionState.EpochStart, 1)
            .Concat(PgsTestFiles.RawSet(nearWrap + 2 * PgsDisplaySets.Clock, PgsCompositionState.Normal, 0))   // written as 1 s after 0
            .ToArray();
        var index = Index(sup);
        index.Sets.Select(s => s.Pts).Should().Equal(nearWrap, nearWrap + 2 * PgsDisplaySets.Clock);
        var from = (nearWrap + PgsDisplaySets.Clock / 2) / 90_000.0;        // inside the event, 0.5 s before the wrap
        var offset = BurnInSubtitleSource.OffsetFor(from);
        offset.Should().Be(Math.Floor(from) - 1);
        var (_, chunk) = Chunk(sup, from, from + 4, offset);
        chunk.Sets.Select(s => s.Pts).Should().OnlyContain(p => p < 10 * PgsDisplaySets.Clock, "relative times stay small: no wrap inside a chunk file");
        chunk.Sets[1].Pts.Should().Be(nearWrap + 2 * PgsDisplaySets.Clock - PgsDisplaySets.Ticks(offset) - PgsDisplaySets.DisplayLead);
        BurnInSubtitleSource.OffsetFor(0.4).Should().Be(0);
        BurnInSubtitleSource.OffsetFor(605.2).Should().Be(604);
    }

    [Fact]
    public void Malformed_files_are_refused()
    {
        var good = PgsTestFiles.BoxEvents(1920, 1080, Box, (2, 5));
        var badMagic = good.ToArray();
        badMagic[0] = (byte)'X';
        var act = () => Index(badMagic);
        act.Should().Throw<PgsFormatException>();
        act = () => Index(good[..^5]);                                        // truncated payload
        act.Should().Throw<PgsFormatException>();
        act = () => Index(PgsTestFiles.SegmentTicks(0, PgsDisplaySets.EndSegment, []));   // END without a composition
        act.Should().Throw<PgsFormatException>();
        act = () => Index(PgsTestFiles.SegmentTicks(0, PgsDisplaySets.CompositionSegment, new byte[11]));   // no END
        act.Should().Throw<PgsFormatException>();
        act = () => Index(PgsTestFiles.SegmentTicks(0, 0x33, []));
        act.Should().Throw<PgsFormatException>();
        Index([]).Sets.Should().BeEmpty();
        PgsDisplaySets.Index(new MemoryStream(PgsDisplaySets.Clear(640, 360, 90))).Sets.Should().ContainSingle()
            .Which.Should().Be(new PgsDisplaySet(90, PgsCompositionState.EpochStart, 0, 0, PgsDisplaySets.HeaderSize * 2 + 11));
    }


    /// <summary> One display set: a PCS, <paramref name="middle"/> segments of type <paramref name="type"/> with <paramref name="size"/>-byte payloads, END. </summary>
    private static byte[] Set(int middle, byte type, int size)
    {
        using var output = new MemoryStream();
        output.Write(PgsTestFiles.SegmentTicks(PgsDisplaySets.Ticks(1), PgsDisplaySets.CompositionSegment, PgsTestFiles.PcsObjects(1920, 1080, 0, PgsCompositionState.EpochStart, false)));
        var payload = new byte[size];
        for (var i = 0; i < middle; i++) output.Write(PgsTestFiles.SegmentTicks(PgsDisplaySets.Ticks(1), type, payload));
        output.Write(PgsTestFiles.SegmentTicks(PgsDisplaySets.Ticks(1), PgsDisplaySets.EndSegment, []));
        return output.ToArray();
    }

    // Resource bounds of the PGS index: segments and bytes per display set, display sets per track.
    [Fact]
    public void A_display_set_with_too_many_segments_or_too_many_bytes_is_refused()
    {
        // MaxSegmentsPerSet counts the PCS and the END: 512 in all is accepted, 513 refused.
        Index(Set(PgsDisplaySets.MaxSegmentsPerSet - 2, PgsDisplaySets.WindowSegment, 1)).Sets.Should().ContainSingle();
        var act = () => Index(Set(PgsDisplaySets.MaxSegmentsPerSet - 1, PgsDisplaySets.WindowSegment, 1));
        act.Should().Throw<PgsFormatException>().WithMessage("*too many segments*");

        // MaxSetBytes (16 MB): 257 full-size object segments (259 segments in all, under the segment cap) are refused, 255 kept.
        Index(Set(255, PgsDisplaySets.ObjectSegment, ushort.MaxValue)).Sets.Should().ContainSingle();
        act = () => Index(Set(257, PgsDisplaySets.ObjectSegment, ushort.MaxValue));
        act.Should().Throw<PgsFormatException>().WithMessage("*is too large*");
    }

    [Fact]
    public void A_track_with_more_display_sets_than_the_cap_is_refused()
    {
        // MaxSets: 400,000 epoch starts 20 ms apart (50 a second, under the density cap; each its own epoch) are indexed,
        // one more is refused.
        static byte[] Track(int count)
        {
            using var output = new MemoryStream(count * 40);
            for (var i = 0; i < count; i++) output.Write(PgsTestFiles.RawSet(PgsDisplaySets.Clock + i * (PgsDisplaySets.Clock / 50L), PgsCompositionState.EpochStart, 0));
            return output.ToArray();
        }
        Index(Track(PgsDisplaySets.MaxSets)).Sets.Should().HaveCount(PgsDisplaySets.MaxSets);
        var act = () => Index(Track(PgsDisplaySets.MaxSets + 1));
        act.Should().Throw<PgsFormatException>().WithMessage("*too many display sets.");
    }

    private static IEnumerable<byte[]> Many(int count, Func<int, byte[]> make) => Enumerable.Range(0, count).Select(make);

    /******************************************************************
     *  Hostile-but-valid tracks, rebuilt leading state
     ******************************************************************/

    // Hostile-but-valid tracks are bounded, a chunk's leading state is one rebuilt display set, and 32-bit times unwrap from the
    // source's start.
    [Fact]
    public void Hostile_canvases_epochs_densities_and_time_order_are_refused()
    {
        // A 16000×16000 canvas costs 1.24 GB of RSS per burn-in ffmpeg; thousands of normal-state sets in one epoch would make
        // each chunk replay them all; sets going back in time would put every later set in every chunk.
        var act = () => Index(PgsTestFiles.RawSet(PgsDisplaySets.Ticks(1), PgsCompositionState.EpochStart, 0, width: 16000, height: 16000));
        act.Should().Throw<PgsFormatException>().WithMessage("*canvas*");
        Index(PgsTestFiles.RawSet(PgsDisplaySets.Ticks(1), PgsCompositionState.EpochStart, 0, width: 3840, height: 2160)).Sets.Should().ContainSingle("UHD fits");

        var longEpoch = PgsTestFiles.RawSet(0, PgsCompositionState.EpochStart, 1, palette: true)
            .Concat(Many(PgsDisplaySets.MaxSetsPerEpoch, i => PgsTestFiles.RawSet(PgsDisplaySets.Clock + i * (PgsDisplaySets.Clock / 50), PgsCompositionState.Normal, 1, palette: true)).SelectMany(b => b))
            .ToArray();
        act = () => Index(longEpoch);
        act.Should().Throw<PgsFormatException>().WithMessage("*epoch*");

        var dense = Many(PgsDisplaySets.MaxSetsPerSecond + 1, i => PgsTestFiles.RawSet(i * 100, i == 0 ? PgsCompositionState.EpochStart : PgsCompositionState.Normal, 0)).SelectMany(b => b).ToArray();
        act = () => Index(dense);
        act.Should().Throw<PgsFormatException>().WithMessage("*one second*");

        var backwards = PgsTestFiles.RawSet(PgsDisplaySets.Ticks(10), PgsCompositionState.EpochStart, 0)
            .Concat(PgsTestFiles.RawSet(PgsDisplaySets.Ticks(5), PgsCompositionState.EpochStart, 0)).ToArray();
        act = () => Index(backwards);
        act.Should().Throw<PgsFormatException>().WithMessage("*time order*");
        // A muxer's small step back is moved up, not refused.
        var jitter = PgsTestFiles.RawSet(PgsDisplaySets.Ticks(10), PgsCompositionState.EpochStart, 0)
            .Concat(PgsTestFiles.RawSet(PgsDisplaySets.Ticks(10) - 900, PgsCompositionState.EpochStart, 0)).ToArray();
        Index(jitter).Sets.Select(s => s.Pts).Should().Equal(PgsDisplaySets.Ticks(10), PgsDisplaySets.Ticks(10));
    }

    [Fact]
    public void A_long_epoch_becomes_one_leading_display_set_with_the_merged_palette_and_the_objects_shown()
    {
        // 3,000 normal-state palette updates since the epoch start (karaoke-style): a chunk after them carries ONE leading set.
        var epoch = PgsTestFiles.UpdatedEpoch(1280, 720, 2, 60);
        var updates = Many(3000, i => PgsTestFiles.SegmentTicks(PgsDisplaySets.Ticks(5) + i * 1500, PgsDisplaySets.CompositionSegment,
                                                                PgsTestFiles.PcsObjects(1280, 720, 10 + i, PgsCompositionState.Normal, true, (0, 40, 600), (1, 940, 40)))
                                              .Concat(PgsTestFiles.SegmentTicks(PgsDisplaySets.Ticks(5) + i * 1500, PgsDisplaySets.PaletteSegment, [0, 2, 2, (byte)(i % 200), 128, 128, 255]))
                                              .Concat(PgsTestFiles.SegmentTicks(PgsDisplaySets.Ticks(5) + i * 1500, PgsDisplaySets.EndSegment, [])).ToArray());
        // The updates go between the epoch's third set (4 s) and its clear (60 s).
        var head = epoch[..IndexOfSet(epoch, 3)];
        var tail = epoch[IndexOfSet(epoch, 3)..];
        var sup = head.Concat(updates.SelectMany(b => b)).Concat(tail).ToArray();
        var index = Index(sup);
        PgsDisplaySets.Window(index, 55, 58).Leading.Should().HaveCount(3003, "the state is the whole epoch");
        using var output = new MemoryStream();
        PgsDisplaySets.WriteChunk(new MemoryStream(sup), index, 55, 58, 53, output).Should().Be(2, "one rebuilt set, then the clear at 60 s (the first at or after the end)");
        var chunk = output.ToArray();
        var set = Index(chunk).Sets[0];
        set.State.Should().Be(PgsCompositionState.EpochStart);
        set.Objects.Should().Be(2);
        var segments = SegmentPayloads(chunk[..(int)Index(chunk).Sets[1].Offset]);
        segments.Select(s => s.Type).Should().Equal(PgsDisplaySets.CompositionSegment, PgsDisplaySets.WindowSegment, PgsDisplaySets.PaletteSegment,
                                                     PgsDisplaySets.ObjectSegment, PgsDisplaySets.ObjectSegment, PgsDisplaySets.ObjectSegment, PgsDisplaySets.EndSegment);
        segments[0].Payload[8].Should().Be(0, "not a palette-only update: everything it shows follows");
        var palette = segments[2].Payload;
        palette[0].Should().Be(0);
        palette.Length.Should().Be(2 + 5 * 3, "entries 0, 1, 2 merged");
        palette[2 + 5 * 1 + 1].Should().Be(128, "index 1 as the palette-only update at 3 s set it");
        palette[2 + 5 * 2 + 1].Should().Be((byte)(2999 % 200), "index 2 as the last update set it");
        segments[4].Payload[3].Should().Be(0x80, "object 1's first fragment");
        segments[5].Payload[3].Should().Be(0x40, "and its last");
    }

    private static int IndexOfSet(byte[] sup, int n)
    {
        var index = Index(sup);
        return (int)index.Sets[n].Offset;
    }

    private static List<(byte Type, byte[] Payload)> SegmentPayloads(byte[] sup)
    {
        var list = new List<(byte, byte[])>();
        for (var at = 0; at + PgsDisplaySets.HeaderSize <= sup.Length;)
        {
            var size = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(sup.AsSpan(at + 11));
            list.Add((sup[at + 10], sup.AsSpan(at + PgsDisplaySets.HeaderSize, size).ToArray()));
            at += PgsDisplaySets.HeaderSize + size;
        }
        return list;
    }

    /******************************************************************
     *  m6 — 32-bit times from the source's start
     ******************************************************************/

    [Fact]
    public void A_track_whose_clock_is_past_the_32_bit_wrap_when_it_starts_is_indexed_on_the_source_clock()
    {
        // The sup muxer writes (uint32) PTS; unwrapped relative to the first set, a TS track whose clock is already past 13.25 h
        // (47,721 s) would be indexed 13.25 h early and no chunk would find its captions.
        var start = 50_000.0;
        var raw = (PgsDisplaySets.Ticks(start + 5) & 0xFFFFFFFF);
        var sup = PgsTestFiles.RawSet(raw, PgsCompositionState.EpochStart, 1, palette: true)
            .Concat(PgsTestFiles.RawSet(raw + PgsDisplaySets.Clock * 3, PgsCompositionState.Normal, 0)).ToArray();
        Index(sup).Sets[0].Pts.Should().BeLessThan(1L << 32, "without the source start: 13.25 h early");
        var anchored = Index(sup, start);
        anchored.Sets.Select(s => s.Pts / (double)PgsDisplaySets.Clock).Should().Equal(start + 5, start + 8);
        PgsDisplaySets.Window(anchored, start + 6, start + 7).Leading.Should().ContainSingle().Which.Objects.Should().Be(1);
    }
}
