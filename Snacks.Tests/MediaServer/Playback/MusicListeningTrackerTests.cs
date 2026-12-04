using FluentAssertions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Music;
using Snacks.Tests.Updates;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     What each device streams of the music library (<see cref="MusicListeningTracker"/>), for the control panel's "Now playing"
///     and a play's History method: a track is listed from its first request for its runtime plus the linger; a request for the
///     next track near the current one's end is the player fetching ahead (held, then taking over when the current one ends); a
///     request for another track earlier is a skip. The FLAC header gives the sample rate and bit depth.
/// </summary>
public sealed class MusicListeningTrackerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 20, 0, 0, TimeSpan.Zero);

    private static MusicTrackNames Track(int id, double seconds = 200) => new(id, $"Track {id}", "Artist", "Album", seconds);

    private static LibraryFile File(int id, string codec = "flac", string path = "/nowhere.flac") => new()
    {
        Id = id, Path = path, Size = 30_000_000, Mtime = 1, Container = "flac", Bitrate = 1_100_000,
        AudioStreamsJson = $$"""[{"index":0,"codec":"{{codec}}","channels":2,"layout":"stereo"}]""",
    };

    [Fact]
    public void A_stream_is_listed_with_its_file_and_how_it_was_served_until_its_runtime_and_the_linger_pass()
    {
        var clock = new ManualClock(Start);
        var tracker = new MusicListeningTracker(clock);
        tracker.Streamed(7, 3, Track(100), File(1000), MusicDelivery.Aac, ["aac", "mp3"], 256_000);

        var listed = tracker.Snapshot().Should().ContainSingle().Subject;
        listed.ItemId.Should().Be(100);
        listed.UserId.Should().Be(7);
        listed.DeviceId.Should().Be(3);
        listed.Delivery.Should().Be("aac");
        listed.OutputCodec.Should().Be("aac");
        listed.OutputBitrate.Should().Be(256_000);
        listed.Codec.Should().Be("flac");
        listed.Channels.Should().Be(2);
        listed.ClientCodecs.Should().Equal("aac", "mp3");
        tracker.DeliveryOf(3, 100).Should().Be(MusicDelivery.Aac);

        clock.Advance(TimeSpan.FromSeconds(200) + MusicListeningTracker.Linger - TimeSpan.FromSeconds(1));
        tracker.Snapshot().Should().ContainSingle("still within its runtime and the linger");
        clock.Advance(TimeSpan.FromSeconds(2));
        tracker.Snapshot().Should().BeEmpty("its runtime and the linger have passed");
    }

    [Fact]
    public void The_next_track_fetched_ahead_is_held_until_the_current_one_ends_and_a_skip_takes_over_at_once()
    {
        var clock = new ManualClock(Start);
        var tracker = new MusicListeningTracker(clock);
        var changes = 0;
        tracker.Changed += () => changes++;
        tracker.Streamed(7, 3, Track(100), File(1000), MusicDelivery.Original, ["flac"]);
        changes.Should().Be(1);

        // 30 s before the end: the player preloads the next track.
        clock.Advance(TimeSpan.FromSeconds(170));
        tracker.Streamed(7, 3, Track(101), File(1001), MusicDelivery.Original, ["flac"]);
        tracker.Snapshot().Should().ContainSingle().Which.ItemId.Should().Be(100, "a preload is not a skip");
        tracker.Lists(3, 101).Should().BeTrue("the next one is known (a Range request of it reads no names)");

        clock.Advance(TimeSpan.FromSeconds(31));
        var now = tracker.Snapshot().Should().ContainSingle().Subject;
        now.ItemId.Should().Be(101, "it took over when the current one would have ended");
        now.ElapsedSeconds.Should().BeApproximately(1, 0.01, "it started when the one before ended, not when it was fetched");

        // Early in a track, another one is a skip.
        clock.Advance(TimeSpan.FromSeconds(20));
        tracker.Streamed(7, 3, Track(102), File(1002), MusicDelivery.Flac, ["alac"]);
        tracker.Snapshot().Should().ContainSingle().Which.ItemId.Should().Be(102);
        tracker.DeliveryOf(3, 101).Should().Be(MusicDelivery.Original, "the track before is still known for its History row");
        changes.Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public void A_range_request_of_the_track_listed_keeps_it_as_it_is_and_devices_are_listed_apart()
    {
        var clock = new ManualClock(Start);
        var tracker = new MusicListeningTracker(clock);
        tracker.Streamed(7, 3, Track(100), File(1000), MusicDelivery.Original, ["flac"]);
        clock.Advance(TimeSpan.FromSeconds(60));
        tracker.Streamed(7, 3, new MusicTrackNames(100, "", null, null, null), File(1000), MusicDelivery.Original, ["flac"]);
        tracker.Streamed(8, 4, Track(200), File(2000, "mp3"), MusicDelivery.Original, null);
        tracker.Streamed(9, 0, Track(300), File(3000), MusicDelivery.Original, null); // no device: not tracked

        var list = tracker.Snapshot();
        list.Should().HaveCount(2);
        list[0].ItemId.Should().Be(100, "oldest first");
        list[0].Title.Should().Be("Track 100", "a Range request keeps the names it had");
        list[0].ElapsedSeconds.Should().BeApproximately(60, 0.01);
        list[1].ClientCodecs.Should().BeNull("the player named none");
    }

    [Fact]
    public void A_flac_header_gives_its_sample_rate_bit_depth_and_channels()
    {
        // fLaC, STREAMINFO (type 0, 34 bytes): 96 kHz, 2 channels, 24 bits.
        var head = new byte[42];
        "fLaC"u8.CopyTo(head);
        head[4] = 0x80; head[7] = 34;
        int rate = 96_000, channels = 2, bits = 24;
        head[18] = (byte)(rate >> 12);
        head[19] = (byte)(rate >> 4);
        head[20] = (byte)(((rate & 0x0F) << 4) | ((channels - 1) << 1) | ((bits - 1) >> 4));
        head[21] = (byte)(((bits - 1) & 0x0F) << 4);
        FlacFormat.Parse(head).Should().Be(new FlacFormat(96_000, 2, 24));

        FlacFormat.Parse("ID3\u0004"u8.ToArray().Concat(new byte[38]).ToArray()).Should().BeNull("not a bare FLAC stream");
        FlacFormat.Parse(head.AsSpan(0, 20)).Should().BeNull("too short");
    }

    [Fact]
    public void A_flac_file_on_disk_is_read_once_for_the_listing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"snacks-tracker-{Guid.NewGuid():N}.flac");
        try
        {
            var head = new byte[64];
            "fLaC"u8.CopyTo(head);
            head[7] = 34;
            int rate = 44_100, channels = 2, bits = 16;
            head[18] = (byte)(rate >> 12);
            head[19] = (byte)(rate >> 4);
            head[20] = (byte)(((rate & 0x0F) << 4) | ((channels - 1) << 1) | ((bits - 1) >> 4));
            head[21] = (byte)(((bits - 1) & 0x0F) << 4);
            System.IO.File.WriteAllBytes(path, head);

            var tracker = new MusicListeningTracker(new ManualClock(Start));
            tracker.Streamed(7, 3, Track(100), File(1000, path: path), MusicDelivery.Original, ["flac"]);
            var listed = tracker.Snapshot().Should().ContainSingle().Subject;
            listed.SampleRate.Should().Be(44_100);
            listed.BitsPerSample.Should().Be(16);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }
}
