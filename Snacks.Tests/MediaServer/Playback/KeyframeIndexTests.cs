using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.Services;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Catalog;
using Snacks.Tests.Pipeline;
using Xunit;
using static Snacks.Tests.MediaServer.Playback.EngineTestSupport;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     The keyframe index: Matroska Cues and MP4 sample tables parsed in C# equal ffprobe's
///     packet scan (the oracle) on generated media — B-frames, irregular GOPs, an MP4 edit list starting at 1.4 s, open-GOP
///     HEVC — the packet-scan fallback measures open-GOP leads, and indexes persist per file version. The packet scan parses
///     ffprobe's CSV from UTF-8 bytes with no allocation per line (a 2-hour TrueHD remux is ~9 M lines); every stream's packets
///     count and move the end position, the video's alone give keyframes; a tail with no packet data after the last packet is
///     accepted (TS, AVI, Matroska) while a read cut short is still refused, and a version whose packets ended early is not read
///     in full again — by a session, the queue or a job — until the retry time has passed.
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class KeyframeIndexTests(PlaybackTestMedia media)
{
    [FfmpegFact]
    public void Matroska_cues_equal_the_packet_scan_on_irregular_gops()
    {
        var path = media.Get("h264.mkv");
        var cues = MatroskaCueReader.Read(path);
        var oracle = PlaybackTestMedia.ProbeKeyframes(path);
        oracle.Length.Should().BeGreaterThan(8, "scene cuts, keyint 48 and forced keyframes make irregular GOPs");
        cues.Keyframes.Should().Equal(oracle);
        cues.ByteSpan.Should().Be(KeyframeByteSpan.Container);
        cues.ByteOffsets.Should().NotBeNull().And.BeInAscendingOrder();
        cues.BytesRead.Should().BeLessThan(new FileInfo(path).Length / 4, "only the header elements and the Cues are read");
    }

    [FfmpegFact]
    public void Matroska_cues_equal_the_packet_scan_for_open_gop_hevc()
    {
        var path = media.Get("hevc-opengop.mkv");
        MatroskaCueReader.Read(path).Keyframes.Should().Equal(PlaybackTestMedia.ProbeKeyframes(path));
    }

    [FfmpegFact]
    public void Mp4_sample_tables_with_an_edit_list_equal_the_packet_scan()
    {
        var path = media.Get("h264-offset.mp4");
        var table = Mp4KeyframeReader.Read(path);
        var oracle = PlaybackTestMedia.ProbeKeyframes(path);
        table.Keyframes.Should().Equal(oracle);
        table.Keyframes[0].Should().BeApproximately(1.4, 0.001, "the empty edit shifts presentation; t = source PTS, start_time not subtracted");
        table.ByteSpan.Should().Be(KeyframeByteSpan.Video);
        table.EndByteOffset.Should().BeGreaterThan(table.ByteOffsets![^1]);
    }

    [FfmpegFact]
    public async Task Video_only_indexes_know_the_size_of_their_first_keyframe()
    {
        // The copy estimate counts segment 0's filler (a copy of the first keyframe) when the video starts late; the MP4
        // sample table and the packet scan both know that sample's size: the first presented keyframe packet's, read by ffprobe.
        foreach (var name in new[] { "h264-offset.mp4", "ds1080low.mp4" })
        {
            var path = media.Get(name);
            var oracle = FirstKeyframePacket(path);
            Mp4KeyframeReader.Read(path).FirstKeyframeBytes.Should().Be(oracle, name);
            (await PacketScanner.ScanAsync(PlaybackBinaries.FfprobePath, path, TimeSpan.FromMinutes(1), null, default)).FirstKeyframeBytes.Should().Be(oracle, name);
        }
        (await PacketScanner.ScanAsync(PlaybackBinaries.FfprobePath, media.Get("h264.mkv"), TimeSpan.FromMinutes(1), null, default)).FirstKeyframeBytes
            .Should().Be(FirstKeyframePacket(media.Get("h264.mkv")));
        MatroskaCueReader.Read(media.Get("h264.mkv")).FirstKeyframeBytes.Should().BeNull("Cues give cluster positions, not sample sizes");

        static long FirstKeyframePacket(string path)
        {
            var start = new System.Diagnostics.ProcessStartInfo(PlaybackBinaries.FfprobePath) { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var argument in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,size,flags", "-of", "csv=p=0", path })
                start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)!;
            var keyframes = process.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(','))
                                   .Where(p => p.Length >= 3 && p[2].StartsWith('K') && p[0] != "N/A")
                                   .Select(p => (Pts: double.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture), Size: long.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture)))
                                   .ToList();
            process.WaitForExit();
            return keyframes.MinBy(k => k.Pts).Size;
        }
    }

    [FfmpegFact]
    public void A_matroska_file_without_cues_and_mpeg_ts_fall_back_to_the_packet_scan()
    {
        var act = () => MatroskaCueReader.Read(media.Get("h264-nocues.mkv"));
        act.Should().Throw<KeyframeIndexUnavailableException>();
        var ts = () => Mp4KeyframeReader.Read(media.Get("h264.ts"));
        ts.Should().Throw<KeyframeIndexUnavailableException>();
    }

    [FfmpegFact]
    public async Task The_packet_scan_measures_open_gop_leads_and_clean_keyframes()
    {
        var open = await PacketScanner.ScanAsync(PlaybackBinaries.FfprobePath, media.Get("hevc-opengop.mkv"), TimeSpan.FromMinutes(1), null, default);
        open.Keyframes.Should().Equal(PlaybackTestMedia.ProbeKeyframes(media.Get("hevc-opengop.mkv")));
        open.Leads[0].Should().Be(0, "the first keyframe is an IDR");
        open.Leads.Skip(1).Should().Contain(lead => lead > 0, "x265's default CRAs have RASL frames presented before them");
        open.Complete.Should().BeTrue();

        var closed = await PacketScanner.ScanAsync(PlaybackBinaries.FfprobePath, media.Get("h264.mkv"), TimeSpan.FromMinutes(1), null, default);
        closed.Leads.Should().OnlyContain(lead => lead == 0, "x264 GOPs are closed");
        closed.ByteOffsets.Should().BeInAscendingOrder();
    }

    [FfmpegFact]
    public async Task The_packet_scan_honours_its_time_budget()
    {
        var act = () => PacketScanner.ScanAsync(PlaybackBinaries.FfprobePath, media.Get("hevc-opengop.mkv"), TimeSpan.FromTicks(1), null, default);
        await act.Should().ThrowAsync<TimeoutException>();
    }

    [FfmpegFact]
    public async Task The_service_indexes_from_the_container_persists_and_falls_back_to_a_background_scan()
    {
        var metadata = media.NewDirectory("kfi");
        var options = new KeyframeIndexOptions { MetadataPathOverride = metadata };
        var mkv = Source(media.Get("h264.mkv"), 11, "matroska", "h264");
        using (var service = new KeyframeIndexService(options, () => metadata))
        {
            var index = await service.GetAsync(mkv, default);
            index.Should().NotBeNull();
            index!.Source.Should().Be(KeyframeIndexSource.MatroskaCues);
            index.Keyframes.Should().Equal(PlaybackTestMedia.ProbeKeyframes(mkv.Path));
            index.OpenGop.Should().BeFalse("the head probe saw only clean x264 keyframes");
            (await service.GetAsync(mkv, default)).Should().BeSameAs(index, "served from memory");
            File.Exists(new KeyframeIndexStore(metadata).PathOf(mkv.Version)).Should().BeTrue();

            // MPEG-TS has no container index: null now, a background packet scan answers later.
            var ts = Source(media.Get("h264.ts"), 12, "mpegts", "h264");
            (await service.GetAsync(ts, default)).Should().BeNull();
            var scanned = await service.ScanAsync(ts, default);
            scanned!.Source.Should().Be(KeyframeIndexSource.PacketScan);
            scanned.Keyframes.Should().Equal(PlaybackTestMedia.ProbeKeyframes(ts.Path));
            (await service.GetAsync(ts, default)).Should().BeSameAs(scanned);
        }

        using (var reopened = new KeyframeIndexService(options, () => metadata))
        {
            var loaded = await reopened.GetAsync(mkv, default);
            loaded!.Keyframes.Should().Equal(PlaybackTestMedia.ProbeKeyframes(mkv.Path), "loaded from the store");
            // A replaced file (new mtime) never reuses the old index; writing it removes the old version.
            var replaced = mkv with { Version = mkv.Version with { Mtime = mkv.Version.Mtime + 1 } };
            var fresh = await reopened.GetAsync(replaced, default);
            fresh!.Mtime.Should().Be(replaced.Version.Mtime);
            File.Exists(new KeyframeIndexStore(metadata).PathOf(mkv.Version)).Should().BeFalse("the stale version was deleted");
        }
    }

    [FfmpegFact]
    public async Task An_open_gop_source_is_detected_and_its_leads_arrive_from_the_background_scan()
    {
        var metadata = media.NewDirectory("kfi-og");
        using var service = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata);
        var source = Source(media.Get("hevc-opengop.mkv"), 21, "matroska", "hevc");
        var first = await service.GetAsync(source, default);
        first!.OpenGop.Should().BeTrue("the head probe found a CRA with leading frames");
        first.HasLeads.Should().BeFalse("Cues carry no leads");
        var scanned = await service.ScanAsync(source, default);   // joins the queued background scan
        scanned!.HasLeads.Should().BeTrue();
        scanned.Keyframes.Should().Equal(first.Keyframes);
        (await service.GetAsync(source, default))!.HasLeads.Should().BeTrue("the scan replaced the container index");
    }

    [Fact]
    public async Task The_store_ignores_corrupt_files_and_other_versions()
    {
        var root = Directory.CreateTempSubdirectory("snacks-kfi-").FullName;
        try
        {
            var store = new KeyframeIndexStore(root);
            var version = new SourceVersion(300, 1000, 42);
            var index = new KeyframeIndex { FileId = 300, Size = 1000, Mtime = 42, Source = KeyframeIndexSource.MatroskaCues, Keyframes = [0, 4.2, 9.1], CreatedAt = DateTime.UtcNow };
            await store.SaveAsync(index, default);
            (await store.LoadAsync(version, default))!.Keyframes.Should().Equal(0, 4.2, 9.1);
            (await store.LoadAsync(version with { Size = 1001 }, default)).Should().BeNull();
            Path.GetFileName(store.PathOf(version)).Should().Be("300-1000-42.json");
            Directory.EnumerateFiles(Path.GetDirectoryName(store.PathOf(version))!, "*.partial").Should().BeEmpty("writes are atomic");

            await File.WriteAllTextAsync(store.PathOf(version), "{ not json");
            (await store.LoadAsync(version, default)).Should().BeNull();
            await File.WriteAllTextAsync(store.PathOf(version), """{"format":1,"fileId":300,"size":1000,"mtime":42,"keyframes":[0,5,4]}""");
            (await store.LoadAsync(version, default)).Should().BeNull("keyframes must ascend");
            store.Delete(300);
            File.Exists(store.PathOf(version)).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [FfmpegFact]
    public void An_mjpeg_movie_is_read_as_the_feature_not_skipped_as_cover_art()
    {
        // A JPEG/PNG video track is not always skipped as cover art, or MJPEG home videos would always go to the scan.
        var path = media.Get("mjpeg.mov");
        var keyframes = Mp4KeyframeReader.Read(path).Keyframes;
        keyframes.Should().Equal(PlaybackTestMedia.ProbeKeyframes(path));
        keyframes.Length.Should().Be(500, "every MJPEG frame is a keyframe");
    }

    [Fact]
    public void A_crafted_sample_count_cannot_drive_allocations_past_the_tables()
    {
        // Arrays of the stts sample-count sum (up to 50 M → ~1.6 GB) must not be allocated before the tables are checked
        // against the moov. A 400-byte moov claiming 10 M samples with a 5-entry stss is read in O(keyframes).
        var path = Path.Combine(media.NewDirectory("crafted"), "Crafted (2001).mp4");
        File.WriteAllBytes(path, CraftedMp4(sampleCount: 10_000_000, syncSamples: [1, 1001, 2001, 3001, 4001], perSampleSizes: false));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var read = Mp4KeyframeReader.Read(path);
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(16L << 20, "memory is O(keyframes), not O(samples)");
        read.Keyframes.Should().Equal(0, 40, 80, 120, 160);

        // A sample-size table that claims more entries than its box holds is refused, not read past.
        File.WriteAllBytes(path, CraftedMp4(sampleCount: 1000, syncSamples: [1], perSampleSizes: true, truncateStsz: true));
        Mp4KeyframeReader.Read(path).ByteOffsets.Should().BeNull("the bogus stsz is ignored");
        File.WriteAllBytes(path, CraftedMp4(sampleCount: 1000, syncSamples: [1], perSampleSizes: false, stssEntriesClaimed: 100_000));
        FluentActions.Invoking(() => Mp4KeyframeReader.Read(path)).Should().Throw<KeyframeIndexUnavailableException>();
    }

    [Fact]
    public void A_matroska_file_padded_with_tiny_elements_gives_up_quickly()
    {
        // The level-1 walk before the first Cluster has an element budget and does not read 16 unbuffered bytes per element.
        var path = Path.Combine(media.NewDirectory("padded"), "Padded (2002).mkv");
        using (var file = File.Create(path))
        {
            file.Write([0x1A, 0x45, 0xDF, 0xA3, 0x80]);                         // empty EBML header
            file.Write([0x18, 0x53, 0x80, 0x67, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);   // Segment, unknown size
            for (var i = 0; i < 200_000; i++) file.Write([0xEC, 0x80]);         // 200 000 empty Void elements
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        FluentActions.Invoking(() => MatroskaCueReader.Read(path)).Should().Throw<KeyframeIndexUnavailableException>().WithMessage("*level-1*");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [FfmpegFact]
    public async Task Builds_are_bounded_and_an_abandoned_build_stops()
    {
        // An aborted create must not leave its build (container read + an ffprobe) running, unbounded.
        if (OperatingSystem.IsWindows()) return;
        var script = Path.Combine(media.NewDirectory("slow-ffprobe"), "ffprobe");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nexec sleep 30\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var metadata = media.NewDirectory("kfi-bounded");
        using var service = new KeyframeIndexService(new KeyframeIndexOptions
        {
            MetadataPathOverride = metadata, MaxPendingBuilds = 1, OpenGopProbeBudget = TimeSpan.FromSeconds(60),
        }, () => metadata, binaries: new TestPlaybackBinaries { Ffprobe = script });

        using var abort = new CancellationTokenSource();
        var first = service.GetAsync(Source(media.Get("hevc-opengop.mkv"), 31, "matroska", "hevc"), abort.Token);   // Cues, then the (slow) open-GOP probe
        await EngineTestSupport.WaitUntilAsync(() => service.BuildsInFlight == 1, "the build runs");
        await FluentActions.Awaiting(() => service.GetAsync(Source(media.Get("h264.mkv"), 32, "matroska", "h264"), CancellationToken.None))
                           .Should().ThrowAsync<KeyframeIndexBusyException>("another file's build is refused while the table is full");
        abort.Cancel();
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();
        await EngineTestSupport.WaitUntilAsync(() => service.BuildsInFlight == 0, "the abandoned build stopped (its ffprobe killed)");
        using var second = new CancellationTokenSource();
        var next = service.GetAsync(Source(media.Get("h264.mkv"), 32, "matroska", "h264"), second.Token);
        await EngineTestSupport.WaitUntilAsync(() => service.BuildsInFlight == 1, "the next build is admitted");
        second.Cancel();
        await FluentActions.Awaiting(() => next).Should().ThrowAsync<OperationCanceledException>();
        await EngineTestSupport.WaitUntilAsync(() => service.BuildsInFlight == 0, "and stops with its last waiter");
    }

    /// <summary> A minimal MP4 (ftyp + moov with one video trak) whose tables claim <paramref name="sampleCount"/> samples. </summary>
    private static byte[] CraftedMp4(int sampleCount, int[] syncSamples, bool perSampleSizes, bool truncateStsz = false, int? stssEntriesClaimed = null)
    {
        static byte[] Box(string type, params byte[][] content)
        {
            var body = content.SelectMany(c => c).ToArray();
            var box = new byte[8 + body.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
            System.Text.Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
            body.CopyTo(box, 8);
            return box;
        }
        static byte[] U32(params uint[] values)
        {
            var bytes = new byte[values.Length * 4];
            for (var i = 0; i < values.Length; i++) System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i * 4), values[i]);
            return bytes;
        }
        var mvhd = Box("mvhd", U32(0, 0, 0, 1000, 0), new byte[80]);
        var mdhd = Box("mdhd", U32(0, 0, 0, 25, 0), U32(0));
        var hdlr = Box("hdlr", U32(0, 0), System.Text.Encoding.ASCII.GetBytes("vide"), new byte[12], [0]);
        var avc1 = Box("avc1", new byte[78]);
        var stsd = Box("stsd", U32(0, 1), avc1);
        var stts = Box("stts", U32(0, 1, (uint)sampleCount, 1));
        var stss = Box("stss", U32(0, (uint)(stssEntriesClaimed ?? syncSamples.Length)), U32(syncSamples.Select(x => (uint)x).ToArray()));
        var stsz = perSampleSizes
            ? Box("stsz", U32(0, 0, (uint)sampleCount), U32(Enumerable.Repeat(100u, truncateStsz ? 10 : sampleCount).ToArray()))
            : Box("stsz", U32(0, 100, (uint)sampleCount));
        var stbl = Box("stbl", stsd, stts, stss, stsz);
        var minf = Box("minf", Box("vmhd", U32(1, 0, 0)), stbl);
        var mdia = Box("mdia", mdhd, hdlr, minf);
        var trak = Box("trak", Box("tkhd", U32(0x7, 0, 0, 1, 0, 0), new byte[64]), mdia);
        return [.. Box("ftyp", System.Text.Encoding.ASCII.GetBytes("isom"), U32(0)), .. Box("moov", mvhd, trak)];
    }

    private static KeyframeSource Source(string path, int fileId, string container, string codec)
    {
        var info = new FileInfo(path);
        return new KeyframeSource(new SourceVersion(fileId, info.Length, info.LastWriteTimeUtc.Ticks), path, container, codec);
    }

    private static PacketScanResult Parse(string csv, int? video, params int[] tally)
    {
        var accumulator = new PacketCsvAccumulator(video, tally);
        var bytes = Encoding.UTF8.GetBytes(csv);
        var used = accumulator.Consume(bytes);
        if (used < bytes.Length) accumulator.Line(bytes.AsSpan(used));
        return accumulator.Result(complete: true);
    }

    /******************************************************************
     *  The packet accumulator
     ******************************************************************/

    [Fact]
    public void Every_streams_packets_count_and_move_the_end_while_only_the_videos_give_keyframes_and_bytes()
    {
        // ffprobe's every-stream CSV: video (stream 0) and an AAC track (stream 1) — the audio ends last, as in a TS whose video
        // stops early, and its idx1-style accounting needs every packet.
        const string csv = "video,0,0.000000,5000,100,K__\n"
                         + "audio,1,0.000000,300,5100,K__\n"
                         + "video,0,0.041708,1200,5400,___\n"
                         + "audio,1,0.021333,310,6600,K__\r\n"
                         + "video,0,2.002000,4800,6910,K__\n"
                         + "audio,1,2.010000,305,11710,K__\n"
                         + "subtitle,2,3.000000,40,N/A,K__\n"
                         + "audio,1,4.000000,280,12015,K__";              // the last line has no line feed
        var scan = Parse(csv, video: 0, 1);
        scan.AllPackets.Should().Be(8, "every stream's packets count — a video-only count would refuse a long low-bitrate AVI's idx1");
        scan.Packets.Should().Be(3);
        scan.Keyframes.Should().Equal(0, 2.002);
        scan.ByteOffsets.Should().Equal(0, 6200);
        scan.EndByteOffset.Should().Be(11_000);
        scan.EndPosition.Should().Be(12_015 + 280, "the audio's last packet ends last");
        scan.Audio[1].Bytes.Should().Be(300 + 310 + 305 + 280);
        scan.Audio[1].Packets.Should().Be(4);

        // A scan limited to the video (an open-GOP head probe): "pts_time,size,pos,flags".
        var head = Parse("0.000000,5000,100,K__\n0.041708,1200,5400,___\n2.002000,4800,6910,K__\n", video: null);
        (head.AllPackets, head.Packets, head.Keyframes.Length, head.EndPosition).Should().Be((3L, 3L, 2, 11_710L));
    }

    [Fact]
    public void A_million_truehd_packet_lines_are_parsed_without_an_allocation_per_line()
    {
        // A line string, two split arrays and their substrings per packet cost ~100 server CPU-s on a 2-hour TrueHD remux (≈ 9 M
        // lines). Lines are fed in 64 KiB reads, as the scanner reads ffprobe's output.
        const int lines = 1_000_000;
        var text = new StringBuilder(lines * 34);
        text.Append("video,0,0.000000,40000,0,K__\n");
        for (var i = 1; i < lines; i++)
            text.Append("audio,1,").Append((i * 0.000833).ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture)).Append(",1234,")
                .Append(40_000 + i * 1300L).Append(",K__\n");
        var bytes = Encoding.UTF8.GetBytes(text.ToString());
        var accumulator = new PacketCsvAccumulator(0, null);
        var buffer = new byte[64 * 1024];
        new PacketCsvAccumulator(0, [1]).Line("audio,1,0.100000,1234,5678,K__"u8);   // JIT and first-use initialisation before measuring

        var before = GC.GetAllocatedBytesForCurrentThread();
        var filled = 0;
        for (var at = 0; at < bytes.Length;)
        {
            var count = Math.Min(buffer.Length - filled, bytes.Length - at);
            bytes.AsSpan(at, count).CopyTo(buffer.AsSpan(filled));
            at += count;
            filled += count;
            var used = accumulator.Consume(buffer.AsSpan(0, filled));
            buffer.AsSpan(used, filled - used).CopyTo(buffer);
            filled -= used;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        accumulator.AllPackets.Should().Be(lines);
        allocated.Should().BeLessThan(lines / 100, $"{allocated} bytes for {lines} lines: no allocation per line");
    }

    /******************************************************************
     *  The tail after the last packet
     ******************************************************************/

    private static string Temp(string name, byte[] content)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("snacks-scan-tail-").FullName, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static byte[] TsPackets(int count)
    {
        var data = new byte[count * 188];
        for (var i = 0; i < count; i++) data[i * 188] = 0x47;
        return data;
    }

    [Fact]
    public void A_tail_without_packet_data_is_no_lost_packet_and_packets_after_the_end_are()
    {
        const long slack = 64 << 10;
        void Check(string name, byte[] content, long end, string? container, TrailingData expected, string because)
        {
            var path = Temp(name, content);
            try { PacketScanTail.Inspect(path, container, end, content.Length, slack).Should().Be(expected, because); }
            finally { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); }
        }

        // MPEG-TS: the last PES's own packets, then zeros or junk (no run of sync bytes) — or more packets (a read cut short).
        var tsEnd = 188 * 1000L;
        var zeros = TsPackets(1000).Concat(TsPackets(20)).Concat(new byte[500_000]).ToArray();
        Check("zeros.ts", zeros, tsEnd, "mpegts", TrailingData.NoPackets, "20 packets of the last PES, then zeros");
        var junk = new byte[400_000];
        new Random(7).NextBytes(junk);
        for (var i = 0; i < junk.Length; i++) if (junk[i] == 0x47) junk[i] = 0x46;
        Check("junk.ts", TsPackets(1000).Concat(junk).ToArray(), tsEnd, "mpegts", TrailingData.NoPackets, "junk holds no sync byte run");
        Check("cut.ts", TsPackets(3000), tsEnd, "mpegts", TrailingData.Packets, "packets go on for 376 000 bytes after the last one read");
        Check("later.ts", TsPackets(1000).Concat(new byte[200_000]).Concat(TsPackets(50)).ToArray(), tsEnd, "mpegts", TrailingData.Packets,
              "a run of packets further on");
        Check("cut.m2ts", Enumerable.Range(0, 3000).SelectMany(_ => new byte[] { 0, 0, 0, 0, 0x47 }.Concat(new byte[187])).ToArray(), 192 * 1000L, "mpegts",
              TrailingData.Packets, "192-byte M2TS packets go on");

        // AVI: after the last chunk only idx1/JUNK chunks (then zeros), or another stream chunk (a read cut short).
        static byte[] Chunk(string id, int length) => Encoding.ASCII.GetBytes(id).Concat(BitConverter.GetBytes(length)).Concat(new byte[length + (length & 1)]).ToArray();
        var movie = new byte[1000];
        Check("index.avi", movie.Concat(Chunk("idx1", 1600)).Concat(Chunk("JUNK", 301)).Concat(new byte[300_000]).ToArray(), 1000, "avi",
              TrailingData.NoPackets, "an idx1 and a JUNK chunk, then zeros");
        Check("cut.avi", movie.Concat(Chunk("01wb", 2000)).Concat(Chunk("00dc", 9000)).ToArray(), 1000, "avi", TrailingData.Packets, "audio and video chunks follow");
        Check("odd.avi", new byte[999].Concat(new byte[1]).Concat(Chunk("00dc", 100)).ToArray(), 999, "avi", TrailingData.Packets, "after a padded odd chunk");
        Check("avix.avi", movie.Concat(Chunk("idx1", 16)).Concat(Chunk("RIFF", 4000)).ToArray(), 1000, "avi", TrailingData.Packets, "an OpenDML RIFF-AVIX follows");

        // Matroska: fonts appended by mkvpropedit (Attachments, no Cluster) — or a Cluster (a read cut short).
        var attachments = new byte[300_000];
        attachments[0] = 0x19; attachments[1] = 0x41; attachments[2] = 0xA4; attachments[3] = 0x69;
        Check("fonts.mkv", new byte[1000].Concat(attachments).ToArray(), 1000, "matroska", TrailingData.NoPackets, "attachments only");
        var cluster = new byte[300_000];
        cluster[123_457] = 0x1F; cluster[123_458] = 0x43; cluster[123_459] = 0xB6; cluster[123_460] = 0x75;
        Check("cut.mkv", new byte[1000].Concat(cluster).ToArray(), 1000, "matroska", TrailingData.Packets, "a Cluster follows");

        // Another container's tail is not inspected (the rule stays as before: refused).
        Check("tail.mp4", new byte[300_000], 1000, "mp4", TrailingData.Packets, "MP4 tails are not inspected");
    }

    [FfmpegFact]
    public async Task A_ts_recording_with_five_percent_trailing_zeros_is_indexed_in_one_scan()
    {
        // A 60 s H.264/AAC TS with 5 % trailing zeros must be indexed, not read in full again on every play and every job attempt
        // (that was 8 whole-file scans in 31 s).
        var directory = Directory.CreateTempSubdirectory("snacks-ts-tail-").FullName;
        try
        {
            var path = Path.Combine(directory, "tail.ts");
            FfmpegTestSupport.Run("-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=20", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=20",
                                  "-c:v", "libx264", "-preset", "ultrafast", "-g", "48", "-pix_fmt", "yuv420p", "-c:a", "aac", "-ac", "2", "-f", "mpegts", path);
            var clean = new FileInfo(path).Length;
            // 1 MiB of zeros (at least 5 %): past the slack (1 % of the file, or 16 B per packet + 64 KiB), so the tail decides.
            using (var stream = new FileStream(path, FileMode.Append)) stream.Write(new byte[Math.Max(clean / 20, 1 << 20)]);
            var info = new FileInfo(path);
            var source = new KeyframeSource(new SourceVersion(1, info.Length, info.LastWriteTimeUtc.Ticks), path, "mpegts", "h264");
            using var service = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = directory }, () => directory);
            var index = await service.ScanAsync(source, CancellationToken.None);
            index.Should().NotBeNull("the zeros after the last packet hold no packet data");
            index!.Keyframes.Should().HaveCountGreaterThanOrEqualTo(10);
            (await new KeyframeIndexStore(directory).LoadAsync(source.Version, CancellationToken.None)).Should().NotBeNull("it is kept for the next sessions");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [FfmpegFact]
    public async Task A_version_whose_packets_ended_early_is_not_read_in_full_again_until_the_retry_time()
    {
        // The 1 h retry gate holds for every reader — the video-byte wait, a create's queued scan and each job attempt. A stand-in
        // ffprobe hands out the first 40 packet lines of a whole TS (a read cut short) and counts its scans.
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("snacks-scan-ended-early-").FullName;
        try
        {
            var path = Path.Combine(directory, "cut.ts");
            FfmpegTestSupport.Run("-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=20", "-c:v", "libx264", "-preset", "ultrafast",
                                  "-g", "48", "-pix_fmt", "yuv420p", "-f", "mpegts", path);
            var counter = Path.Combine(directory, "scans.txt");
            var script = Path.Combine(directory, "ffprobe-cut.sh");
            File.WriteAllText(script, "#!/bin/bash\ncase \"$*\" in *stream=index*) exec '" + PlaybackBinaries.FfprobePath + "' \"$@\" ;; esac\n"
                                      + "echo scan >> '" + counter + "'\n'" + PlaybackBinaries.FfprobePath + "' \"$@\" | head -n 40\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            int Scans() => File.Exists(counter) ? File.ReadAllLines(counter).Length : 0;
            var info = new FileInfo(path);
            var file = new LibraryFile { Id = 1, Path = path, Size = info.Length, Mtime = info.LastWriteTimeUtc.Ticks, Container = "mpegts", VideoCodec = "h264" };
            var source = new KeyframeSource(new SourceVersion(1, file.Size, file.Mtime), path, "mpegts", "h264");
            var options = new KeyframeIndexOptions { MetadataPathOverride = directory };

            using (var service = new KeyframeIndexService(options, () => directory, binaries: new TestPlaybackBinaries { Ffprobe = script }))
            {
                var first = (await FluentActions.Awaiting(() => service.ScanAsync(source, CancellationToken.None)).Should().ThrowAsync<KeyframeScanCutShortException>()).Which;
                (first.Kind, first.Remembered).Should().Be((KeyframeScanCut.EndsEarly, false));
                Scans().Should().Be(1);

                // Within the retry time: no scan by a direct request, the queue, a session's video-byte wait or a background job.
                (await FluentActions.Awaiting(() => service.ScanAsync(source, CancellationToken.None)).Should().ThrowAsync<KeyframeScanCutShortException>())
                    .Which.Remembered.Should().BeTrue();
                service.EnqueueScan(source).Should().BeFalse();
                (await service.VideoBytesAsync(source, TimeSpan.FromSeconds(5), CancellationToken.None)).Should().BeNull();
                (await KeyframeDecoder.IndexAsync(service, file, CancellationToken.None)).Should().BeNull("the job fails (and retries later) instead of deferring");
                Scans().Should().Be(1, "one whole-file read for the version");
            }

            // A restart (or the retry time passing) reads it again: a read error is not the file's fault.
            using (var again = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = directory, ScanRetryAfter = TimeSpan.Zero },
                                                    () => directory, binaries: new TestPlaybackBinaries { Ffprobe = script }))
            {
                await FluentActions.Awaiting(() => again.ScanAsync(source, CancellationToken.None)).Should().ThrowAsync<KeyframeScanCutShortException>();
                Scans().Should().Be(2);
                await FluentActions.Awaiting(() => again.ScanAsync(source, CancellationToken.None)).Should().ThrowAsync<KeyframeScanCutShortException>();
                Scans().Should().Be(3, "with no retry time each request reads again");
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // The copied video's rate through the keyframe index: the one-time video packet scan of a Matroska file (whose Cues count
    // container bytes) — kept per file version, joined by later callers, and not tied to a caller's wait.
    [FfmpegFact]
    public async Task A_matroska_cues_index_is_replaced_by_its_video_packet_scan_once_per_file_version()
    {
        var metadata = media.NewDirectory("kfi-video-bytes");
        var options = new KeyframeIndexOptions { MetadataPathOverride = metadata };
        var path = media.Get("ds1080multi.mkv");
        var source = Source(path, 41, "matroska", "h264");
        var videoBytes = PlaybackTestMedia.ProbeVideoBytes(path);
        using (var service = new KeyframeIndexService(options, () => metadata))
        {
            var cues = await service.GetAsync(source, default);
            cues!.ByteSpan.Should().Be(KeyframeByteSpan.Container, "Matroska Cues point at clusters, which hold every track");
            (cues.EndByteOffset!.Value - cues.ByteOffsets![0]).Should().BeGreaterThan(2 * videoBytes, "the clusters hold 2.5 × the video's bytes");

            var scanned = await service.VideoBytesAsync(source, TimeSpan.FromMinutes(2), default);
            scanned!.ByteSpan.Should().Be(KeyframeByteSpan.Video);
            scanned.Source.Should().Be(KeyframeIndexSource.PacketScan);
            scanned.EndByteOffset.Should().Be(videoBytes, "the scan counts the video packets only");
            scanned.Keyframes.Should().Equal(cues.Keyframes, "the same keyframes: the plan does not change");
            (await service.GetAsync(source, default)).Should().BeSameAs(scanned, "it replaced the Cues index in memory");
            (await service.VideoBytesAsync(source, TimeSpan.Zero, default)).Should().BeSameAs(scanned, "known: no wait, no scan");
        }
        using (var reopened = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata,
                                                       binaries: new TestPlaybackBinaries { Ffprobe = "/nonexistent/ffprobe" }))
        {
            var loaded = await reopened.GetAsync(source, default);
            loaded!.ByteSpan.Should().Be(KeyframeByteSpan.Video, "persisted for the file version (no ffprobe needed)");
            (await reopened.VideoBytesAsync(source, TimeSpan.Zero, default))!.EndByteOffset.Should().Be(videoBytes);
        }
    }

    [FfmpegFact]
    public async Task A_video_bytes_scan_whose_caller_cannot_wait_runs_on_for_the_next_one()
    {
        var metadata = media.NewDirectory("kfi-video-bytes-nowait");
        using var service = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata);
        // The only caller does not wait (a PATCH, or a create whose wait ran out): the scan it started is nobody's to abandon —
        // it runs to its end and replaces the Cues index, with no later call starting another one.
        foreach (var (source, abort) in new[] { (Source(media.Get("ds1080multi.mkv"), 42, "matroska", "h264"), false), (Source(media.Get("ds1080multi.mkv"), 43, "matroska", "h264"), true) })
        {
            (await service.GetAsync(source, default))!.ByteSpan.Should().Be(KeyframeByteSpan.Container);
            using var aborted = new CancellationTokenSource();
            if (abort) aborted.Cancel();
            (await service.VideoBytesAsync(source, abort ? TimeSpan.FromMinutes(1) : TimeSpan.Zero, aborted.Token))
                .Should().BeNull(abort ? "an aborted wait answers at once" : "not scanned yet: the scan started, nobody waits for it");
            KeyframeIndex? landed = null;
            await WaitUntilAsync(() => (landed = service.GetAsync(source, default).GetAwaiter().GetResult()) is { ByteSpan: KeyframeByteSpan.Video },
                                 "the scan its caller left ran to its end", TimeSpan.FromMinutes(2));
            landed!.EndByteOffset.Should().Be(PlaybackTestMedia.ProbeVideoBytes(source.Path));
            File.Exists(new KeyframeIndexStore(metadata).PathOf(source.Version)).Should().BeTrue();
        }
    }

    // A failed video-bytes scan is not started again at every play (a remux over the scan budget would be read in full each time).
    [Fact]
    public async Task A_version_whose_video_bytes_scan_failed_is_not_scanned_again_until_the_retry_interval()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = media.NewDirectory("video-bytes-retry");
        // An ffprobe that fails every whole-file scan (no -read_intervals) and counts them; the open-GOP head probe and the scan's
        // header read (its video stream index) fail too, uncounted.
        var count = Path.Combine(dir, "scans");
        var script = Path.Combine(dir, "ffprobe");
        await File.WriteAllTextAsync(script, "#!/bin/sh\ncase \"$*\" in *read_intervals*|*stream=index*) ;; *) echo x >> '" + count + "' ;; esac\necho 'cannot read' >&2\nexit 1\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        int Scans() => File.Exists(count) ? File.ReadAllLines(count).Length : 0;
        var source = new KeyframeSource(new SourceVersion(61, 1, 1), Path.Combine(dir, "missing.mkv"), "matroska", "h264");

        var options = new KeyframeIndexOptions { MetadataPathOverride = Path.Combine(dir, "metadata") };
        var binaries = new TestPlaybackBinaries { Ffprobe = script };
        using (var service = new KeyframeIndexService(options, () => options.MetadataPathOverride!, binaries: binaries))
        {
            (await service.VideoBytesAsync(source, TimeSpan.FromSeconds(30), default)).Should().BeNull("the scan failed");
            Scans().Should().Be(1);
            for (var i = 0; i < 3; i++) (await service.VideoBytesAsync(source, TimeSpan.FromSeconds(30), default)).Should().BeNull();
            Scans().Should().Be(1, "a failed version is not read again within the retry interval");
            service.Invalidate(61);                                         // the file changed: a new version may be scanned
            (await service.VideoBytesAsync(source, TimeSpan.FromSeconds(30), default)).Should().BeNull();
            Scans().Should().Be(2);
        }
        options.ScanRetryAfter = TimeSpan.Zero;
        using (var retrying = new KeyframeIndexService(options, () => options.MetadataPathOverride!, binaries: binaries))
        {
            for (var i = 0; i < 2; i++) (await retrying.VideoBytesAsync(source, TimeSpan.FromSeconds(30), default)).Should().BeNull();
            Scans().Should().Be(4, "with no retry interval every play scans again");
        }
    }

    // The packet scan's audio tally and the measured rate it gives a copied track.
    [Fact]
    public async Task An_index_keeps_its_audio_tallies_on_disk()
    {
        var dir = Directory.CreateTempSubdirectory("snacks-kfi-tally-").FullName;
        try
        {
            var store = new KeyframeIndexStore(dir);
            var index = new KeyframeIndex
            {
                FileId = 7, Size = 1000, Mtime = 42, Source = KeyframeIndexSource.PacketScan, Keyframes = [0, 2], ByteOffsets = [0, 500], EndByteOffset = 900,
                ByteSpan = KeyframeByteSpan.Video, AudioStreams = new() { [1] = new AudioStreamTally(96_000, 563, 12.0) }, CreatedAt = DateTime.UtcNow,
            };
            await store.SaveAsync(index, default);
            var loaded = await new KeyframeIndexStore(dir).LoadAsync(index.Version, default);
            loaded!.AudioStreams.Should().BeEquivalentTo(index.AudioStreams, "a reopened server declares the measured rate too");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [FfmpegFact]
    public async Task The_packet_scan_tallies_the_audio_streams_it_is_asked_for_in_the_same_pass()
    {
        using var ownMedia = new PlaybackTestMedia();
        var path = ownMedia.Get("dsaaclow.mkv");
        var plain = await PacketScanner.ScanAsync(Snacks.MediaServer.Playback.Ffmpeg.PlaybackBinaries.FfprobePath, path, TimeSpan.FromMinutes(1), null, default);
        var tallied = await PacketScanner.ScanAsync(Snacks.MediaServer.Playback.Ffmpeg.PlaybackBinaries.FfprobePath, path, TimeSpan.FromMinutes(1), null, default, [1]);
        plain.Audio.Should().BeEmpty();
        tallied.Keyframes.Should().Equal(plain.Keyframes, "the video part is the same scan");
        tallied.ByteOffsets.Should().Equal(plain.ByteOffsets);
        tallied.EndByteOffset.Should().Be(PlaybackTestMedia.ProbeVideoBytes(path));
        var audio = tallied.Audio[1];
        var bytes = PlaybackTestMedia.Capture(Snacks.MediaServer.Playback.Ffmpeg.PlaybackBinaries.FfprobePath, "-v", "error", "-select_streams", "a:0",
                                              "-show_entries", "packet=size", "-of", "csv=p=0", path)
                                     .Split('\n', StringSplitOptions.RemoveEmptyEntries).Sum(l => long.Parse(l.Trim().TrimEnd(','), CultureInfo.InvariantCulture));
        audio.Bytes.Should().Be(bytes, "every packet of the AAC track");
        audio.Seconds.Should().BeApproximately(12, 0.2);
        (audio.Bytes * 8 / audio.Seconds).Should().BeInRange(48_000, 80_000, "a 64 kb/s track");
    }

    [FfmpegFact]
    public async Task A_video_bytes_request_does_not_wait_for_a_scan_the_read_rate_cannot_finish_in_time()
    {
        var metadata = media.NewDirectory("kfi-wait-rate");
        var path = media.Get("ds1080multi.mkv");
        var info = new FileInfo(path);
        var source = new KeyframeSource(new SourceVersion(51, info.Length, info.LastWriteTimeUtc.Ticks), path, "matroska", "h264");
        var options = new KeyframeIndexOptions { MetadataPathOverride = metadata, AssumedScanBytesPerSecond = 1_000, ScanRateSampleMinBytes = 0 };
        using var service = new KeyframeIndexService(options, () => metadata);
        (await service.GetAsync(source, default))!.ByteSpan.Should().Be(KeyframeByteSpan.Container);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        (await service.VideoBytesAsync(source, TimeSpan.FromMinutes(2), default)).Should().BeNull("about 19 MB at an assumed 1 kB/s cannot end within 2 minutes");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "no wait");
        KeyframeIndex? landed = null;
        await EngineTestSupport.WaitUntilAsync(() => (landed = service.GetAsync(source, default).GetAwaiter().GetResult()) is { ByteSpan: KeyframeByteSpan.Video },
                                               "the scan nobody waited for ran to its end", TimeSpan.FromMinutes(2));
        service.ScanBytesPerSecond.Should().BeGreaterThan(100_000, "the finished scan's read rate replaces the assumed one");

        // Another version of the same size: at the measured rate it ends within the wait, so a create waits for it.
        var other = source with { Version = source.Version with { FileId = 52 } };
        (await service.GetAsync(other, default))!.ByteSpan.Should().Be(KeyframeByteSpan.Container);
        (await service.VideoBytesAsync(other, TimeSpan.FromMinutes(2), default))!.ByteSpan.Should().Be(KeyframeByteSpan.Video, "waited for");
    }

    // The keyframe builds' read concurrency (a stand-in ffprobe counts the scans at once).
    [FfmpegFact]
    public async Task At_most_two_keyframe_builds_read_files_at_once()
    {
        // Builds beyond MaxConcurrentBuilds wait for a slot (none may run past the limit).
        if (OperatingSystem.IsWindows()) return;
        var log = Path.Combine(media.NewDirectory("build-log"), "starts.log");
        var ffprobe = media.Tool("counting-ffprobe", "ffprobe", $"echo started >> '{log}'\nexec sleep 30");
        var metadata = media.NewDirectory("build-metadata");
        using var service = new KeyframeIndexService(new KeyframeIndexOptions
        {
            MetadataPathOverride = metadata, OpenGopProbeBudget = TimeSpan.FromSeconds(60),
        }, () => metadata, binaries: new TestPlaybackBinaries { Ffprobe = ffprobe });
        using var stop = new CancellationTokenSource();
        var path = media.Get("hevc-opengop.mkv");
        var info = new FileInfo(path);
        var builds = Enumerable.Range(71, 3)
            .Select(id => service.GetAsync(new KeyframeSource(new SourceVersion(id, info.Length, info.LastWriteTimeUtc.Ticks), path, "matroska", "hevc"), stop.Token))
            .ToList();
        await EngineTestSupport.WaitUntilAsync(() => File.Exists(log) && File.ReadAllLines(log).Length >= 2, "two builds probe");
        await Task.Delay(500);
        File.ReadAllLines(log).Should().HaveCount(2, "the third build waits for a slot");
        service.BuildsInFlight.Should().Be(3);
        stop.Cancel();
        foreach (var build in builds) await FluentActions.Awaiting(() => build).Should().ThrowAsync<OperationCanceledException>();
        await EngineTestSupport.WaitUntilAsync(() => service.BuildsInFlight == 0, "every build stopped");
    }

    /// <summary> <paramref name="text"/> as one single-quoted bash word. </summary>
    private static string Quote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>
    ///     A clip whose colour changes every second at x.5 s (index ⌊t + 0.5⌋ + 1, never black) at <paramref name="fps"/> with a
    ///     keyframe every <paramref name="gop"/> frames and <paramref name="bframes"/> B-frames, optionally with a stereo AAC track
    ///     (as long as the video, or <paramref name="audioSeconds"/>); an MPEG-TS for a <c>.ts</c> name.
    /// </summary>
    private string GopColourClip(string name, string size, double seconds, int fps = 24, int gop = 24, int bframes = 2, bool audio = false, double? audioSeconds = null)
    {
        var path = Path.Combine(media.NewDirectory("generator-" + Path.GetFileNameWithoutExtension(name)), name);
        var length = seconds.ToString(CultureInfo.InvariantCulture);
        var source = $"color=c=black:s={size}:r={fps}:d={length},format=gbrp," +
                     "geq=r='mod((floor(T+0.5)+1)*53\\,256)':g='mod((floor(T+0.5)+1)*101\\,256)':b='mod((floor(T+0.5)+1)*197\\,256)',format=yuv420p";
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", source };
        if (audio || audioSeconds != null)
            args.AddRange(["-f", "lavfi", "-i", $"sine=f=300:r=48000:d={(audioSeconds ?? seconds).ToString(CultureInfo.InvariantCulture)}"]);
        args.AddRange(["-c:v", "libx264", "-preset", "ultrafast", "-bf", bframes.ToString(CultureInfo.InvariantCulture), "-g", gop.ToString(CultureInfo.InvariantCulture),
                       "-keyint_min", gop.ToString(CultureInfo.InvariantCulture), "-sc_threshold", "0", "-pix_fmt", "yuv420p"]);
        if (audio || audioSeconds != null) args.AddRange(["-c:a", "aac", "-ac", "2"]);
        if (name.EndsWith(".ts", StringComparison.Ordinal)) args.AddRange(["-f", "mpegts"]);
        args.Add(path);
        Run(PlaybackBinaries.FfmpegPath, args);
        return path;
    }

    /******************************************************************
     *  A packet scan is kept only when it read the whole file
     ******************************************************************/

    /// <summary> An ffprobe stand-in: a bash script around the real one (<c>$FFPROBE</c>). </summary>
    private string ProbeScript(string name, string body)
    {
        var path = Path.Combine(media.NewDirectory("generator-probe-scripts-" + name), name + ".sh");
        File.WriteAllText(path, "#!/bin/bash\nFFPROBE=" + Quote(PlaybackBinaries.FfprobePath) + "\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static async Task<LibraryFile> ProbeAsync(string path, int id = 1)
    {
        var probe = await new FfprobeMediaProbe(new FfprobeService()).ProbeAsync(path, LibraryFileKind.Video, CancellationToken.None);
        probe.Facts.Should().NotBeNull(probe.Error);
        var info = new FileInfo(path);
        var file = new LibraryFile
        {
            Id = id, Path = path, PathKey = path, Directory = Path.GetDirectoryName(path)!, FileName = Path.GetFileName(path),
            Kind = LibraryFileKind.Video, Size = info.Length, Mtime = info.LastWriteTimeUtc.Ticks,
        };
        probe.Facts!.ApplyTo(file);
        return file;
    }

    private static byte[] Run(string program, IEnumerable<string> args)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var output = new MemoryStream();
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardOutput.BaseStream.CopyTo(output);
        process.WaitForExit();
        process.ExitCode.Should().Be(0, stderr.Result);
        return output.ToArray();
    }

    // A packet scan is the file's index only when it is whole: a scan cut short or whose file went out of reach is never kept, and
    // the background queue moves on to the next file.
    [Fact]
    public void A_finished_scan_is_the_files_index_only_when_the_file_is_still_that_version_and_its_packets_reach_the_end_of_the_file()
    {
        // How far into the file the read got decides (every stream's packets, positions plus sizes), not the video's time span
        // against the probed duration — that rule would refuse a whole TS whose video ends before its audio.
        // A 10 MB file: the slack is the larger of 1 % (100 000 B) and 16 B per packet read + 64 KiB (a trailing index).
        var path = Path.Combine(media.NewDirectory("generator-cut-short-rule"), "rule.ts");
        // What follows the last packet read decides too — here the file holds TS packets from 8 MB on (a read cut short leaves
        // packets after it); a tail that holds none is accepted (KeyframeIndexTests).
        using (var stream = File.Create(path))
        {
            stream.SetLength(10_000_000);
            var packet = new byte[188];
            packet[0] = 0x47;
            stream.Position = 8_000_000;
            while (stream.Position + 188 <= 10_000_000) stream.Write(packet);
        }
        var info = new FileInfo(path);
        var version = new SourceVersion(1, info.Length, info.LastWriteTimeUtc.Ticks);
        static PacketScanResult Scan(long? end, long packets) => new([1.4], [0], [0], 0, 0, true) { EndPosition = end, AllPackets = packets };
        var options = new KeyframeIndexOptions();
        string? Rule(KeyframeSource source, PacketScanResult scan) => KeyframeIndexService.CutShort(source, scan, options);
        var source = new KeyframeSource(version, path, "mpegts", "h264");

        Rule(source, Scan(9_999_900, 1_000)).Should().BeNull("the packets reach the end of the file");
        Rule(source, Scan(9_910_000, 1_000)).Should().BeNull("0.9 % left unread: within the 1 % (more than 16 B per packet + 64 KiB)");
        Rule(source, Scan(9_890_000, 1_000)).Should().Contain("read 98.9 % of the file (9890000 of 10000000 bytes)", "1.1 % left unread");
        Rule(source, Scan(8_000_000, 1_000)).Should().Contain("read 80 %", "a read error stopped the scan at 80 %");
        Rule(source, Scan(9_500_000, 30_000)).Should().BeNull("16 B × 30 000 packets + 64 KiB: an AVI's idx1 after the last packet");
        Rule(source, Scan(9_500_000, 20_000)).Should().NotBeNull("16 B × 20 000 packets + 64 KiB is 385 536 B, less than the 500 000 B left");
        Rule(source, Scan(null, 1_000)).Should().BeNull("no packet carried a position: only the file is checked");
        Rule(source with { Version = version with { Size = version.Size + 1 } }, Scan(9_999_900, 1_000)).Should().Contain("changed");
        Rule(source with { Version = version with { Mtime = version.Mtime + 1 } }, Scan(9_999_900, 1_000)).Should().Contain("changed");
        Rule(source with { Path = path + ".missing" }, Scan(9_999_900, 1_000)).Should().Contain("out of reach");
        File.Delete(path);
    }

    [FfmpegFact]
    public async Task A_packet_scan_whose_file_went_out_of_reach_by_its_end_is_never_kept()
    {
        // The second signal: the scan handed out every packet line, but the file was gone when it ended (a share that dropped as
        // ffprobe finished) — the scan cannot be trusted to have read it. Asked directly, so no background scan races the rename.
        var path = GopColourClip("scan-gone.ts", "320x180", 30, fps: 24, gop: 48);
        var file = await ProbeAsync(path);
        var version = new SourceVersion(file.Id, file.Size, file.Mtime);
        var source = new KeyframeSource(version, path, file.Container, file.VideoCodec);
        var metadata = media.NewDirectory("generator-meta-scan-gone");
        // (The scan's header read of the video stream index passes through, the rename follows the packet scan.)
        var renaming = ProbeScript("scan-gone", "case \"$*\" in *stream=index*) exec \"$FFPROBE\" \"$@\" ;; esac\n"
                                                + "\"$FFPROBE\" \"$@\"\ncode=$?\nmv -- " + Quote(path) + " " + Quote(path + ".away") + "\nexit $code");
        try
        {
            using var service = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata,
                                                   binaries: new TestPlaybackBinaries { Ffprobe = renaming });
            await FluentActions.Awaiting(() => service.ScanAsync(source, CancellationToken.None)).Should().ThrowAsync<KeyframeScanCutShortException>()
                               .WithMessage("*out of reach*");
            (await new KeyframeIndexStore(metadata).LoadAsync(version, CancellationToken.None)).Should().BeNull();
        }
        finally
        {
            if (File.Exists(path + ".away")) File.Move(path + ".away", path);
        }
        using var back = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata);
        (await back.ScanAsync(source, CancellationToken.None))!.Keyframes.Should().Equal(PlaybackTestMedia.ProbeKeyframes(path), "once it is back the whole scan is kept");
    }

    [FfmpegFact]
    public async Task The_background_scan_queue_scans_the_next_file_after_one_whose_scan_was_cut_short()
    {
        // The queue's worker takes a cut-short scan as "no index"; were the exception to escape, the worker
        // loop would end and nothing would be scanned in the background again until a restart.
        var cutPath  = GopColourClip("queue-cut.ts", "320x180", 20, fps: 24, gop: 48, audio: true);
        var nextPath = GopColourClip("queue-next.ts", "320x180", 20, fps: 24, gop: 48, audio: true);
        var cutFile  = await ProbeAsync(cutPath, id: 1);
        var nextFile = await ProbeAsync(nextPath, id: 2);
        static KeyframeSource SourceOf(LibraryFile file) => new(new SourceVersion(file.Id, file.Size, file.Mtime), file.Path, file.Container, file.VideoCodec);
        var metadata = media.NewDirectory("generator-meta-queue");
        var store = new KeyframeIndexStore(metadata);
        var truncating = ProbeScript("queue-cut", "case \"$*\" in *queue-cut.ts*) \"$FFPROBE\" \"$@\" | head -n 40 ;; *) exec \"$FFPROBE\" \"$@\" ;; esac");
        using var service = new KeyframeIndexService(new KeyframeIndexOptions { MetadataPathOverride = metadata }, () => metadata,
                                                   binaries: new TestPlaybackBinaries { Ffprobe = truncating });

        service.EnqueueScan(SourceOf(cutFile)).Should().BeTrue();
        service.EnqueueScan(SourceOf(nextFile)).Should().BeTrue();
        await EngineTestSupport.WaitUntilAsync(() => File.Exists(store.PathOf(SourceOf(nextFile).Version)), "the queue scanned the file after the cut-short one",
                                               TimeSpan.FromSeconds(60));
        (await store.LoadAsync(SourceOf(nextFile).Version, CancellationToken.None))!.Keyframes.Should().Equal(PlaybackTestMedia.ProbeKeyframes(nextPath));
        File.Exists(store.PathOf(SourceOf(cutFile).Version)).Should().BeFalse("nothing of the cut-short scan is kept");
    }
}
