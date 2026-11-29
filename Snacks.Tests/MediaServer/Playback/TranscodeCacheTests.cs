using FluentAssertions;
using Snacks.MediaServer;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     The transcode cache: case-safe rendition directories, startup cleanup of partial files, size
///     accounting, LRU eviction down to 90 % that never touches pinned files (demand windows, explicit pins) and keeps a
///     rendition's init until its last segment is gone.
/// </summary>
public sealed class TranscodeCacheTests : IDisposable
{
    private readonly string _root = EngineTestSupport.TempDirectory("cache");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void Rendition_directories_are_hex_so_keys_differing_in_case_never_collide()
    {
        var lower = TranscodeCache.DirectoryName("abcdefghijklmnopqrstuv");
        var upper = TranscodeCache.DirectoryName("ABCDEFGHIJKLMNOPQRSTUV");
        lower.Should().MatchRegex("^[0-9a-f]{32}$");
        lower.Should().NotBe(upper);
        TranscodeCache.DirectoryName("abcdefghijklmnopqrstuv").Should().Be(lower, "stable");
        var cache = new TranscodeCache(_root, () => 1000);
        cache.SegmentPath("abcdefghijklmnopqrstuv", 7).Should().Be(Path.Combine(_root, "r", lower[..2], lower, "7.m4s"));
    }

    [Fact]
    public void Startup_removes_partial_files_and_indexes_the_rest()
    {
        var cache = new TranscodeCache(_root, () => 1L << 30);
        var dir = cache.RenditionDirectory("key1");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "init.mp4"), new byte[100]);
        File.WriteAllBytes(Path.Combine(dir, "0.m4s"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(dir, ".1.m4s.abc123.partial"), new byte[500]);
        Directory.CreateDirectory(Path.Combine(_root, "tmp"));
        File.WriteAllBytes(Path.Combine(_root, "tmp", ".splitter-x.partial"), new byte[500]);
        File.WriteAllBytes(Path.Combine(_root, "tmp", ".mc_x.fifo"), []);

        cache.Initialize();
        cache.PartialFilesRemoved.Should().Be(3);
        File.Exists(Path.Combine(dir, ".1.m4s.abc123.partial")).Should().BeFalse();
        cache.TotalBytes.Should().Be(1100);
        cache.SegmentsOf("key1").Should().Equal(0);
        cache.HasInit("key1").Should().BeTrue();
    }

    [Fact]
    public void Eviction_is_lru_to_ninety_percent_and_skips_pins()
    {
        long max = 10_000;
        var cache = new TranscodeCache(_root, () => max);
        cache.Initialize();
        var dir = cache.RenditionDirectory("key1");
        Directory.CreateDirectory(dir);
        void Add(int n)
        {
            var path = cache.SegmentPath("key1", n);
            File.WriteAllBytes(path, new byte[1000]);
            cache.Record(path, 1000);
            Thread.Sleep(2);
        }
        for (var n = 0; n < 12; n++) Add(n);                                    // 12 000 > 10 000
        cache.IsOverLimit.Should().BeTrue();
        cache.Touch(cache.SegmentPath("key1", 0));                              // most recently used now
        using var pin = cache.Pin(cache.SegmentPath("key1", 1));
        var pins = new TranscodeCachePins();
        pins.Renditions[TranscodeCache.DirectoryName("key1")] = [(2, 3)];      // a demand window

        var victims = cache.Trim(pins);
        cache.TotalBytes.Should().BeLessThanOrEqualTo(9_000);
        victims.Select(v => v.Segment).Should().Equal(4, 5, 6);
        foreach (var kept in new[] { 0, 1, 2, 3, 7 }) File.Exists(cache.SegmentPath("key1", kept)).Should().BeTrue($"segment {kept} is kept");
        File.Exists(cache.SegmentPath("key1", 4)).Should().BeFalse();
        cache.Trim(pins).Should().BeEmpty("below the limit nothing is evicted");
    }

    [Fact]
    public void An_init_goes_only_after_its_last_segment()
    {
        var cache = new TranscodeCache(_root, () => 50);
        cache.Initialize();
        Directory.CreateDirectory(cache.RenditionDirectory("key1"));
        var init = cache.InitPath("key1");
        File.WriteAllBytes(init, new byte[60]);
        cache.Record(init, 60);                                                // oldest file
        Thread.Sleep(2);
        var segment = cache.SegmentPath("key1", 0);
        File.WriteAllBytes(segment, new byte[60]);
        cache.Record(segment, 60);

        var pins = new TranscodeCachePins();
        pins.Renditions[TranscodeCache.DirectoryName("key1")] = [(0, 0)];      // open rendition, segment 0 in a window
        cache.Trim(pins).Should().BeEmpty("the segment is pinned and the init stays while a segment remains");

        var victims = cache.Trim(new TranscodeCachePins());
        victims.Select(v => v.IsInit).Should().Equal(false, true);
        cache.TotalBytes.Should().Be(0);
        Directory.Exists(cache.RenditionDirectory("key1")).Should().BeFalse("an emptied rendition directory is removed");
    }

    [Fact]
    public void Files_the_cache_did_not_create_are_never_counted_evicted_or_deleted()
    {
        // Initialize must not adopt every file under the root for Trim to delete the oldest — a cache folder pointed at a
        // media volume or a shared tmpfs would lose the user's files on the first segment written.
        var cache = new TranscodeCache(_root, () => 1000);
        cache.Initialize();
        var foreign = new[]
        {
            Path.Combine(_root, "Holiday (2019).mkv"),
            Path.Combine(_root, "r", "notes.txt"),
            Path.Combine(_root, "r", "ab", "abcd", "readme.md"),
            Path.Combine(_root, "f", "music", "Album Track.flac"),
            Path.Combine(_root, "tmp", "download.partial"),
            Path.Combine(_root, "elsewhere", ".hidden.partial"),
        };
        foreach (var path in foreign)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[5000]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddYears(-1));      // older than anything the cache writes
        }
        var segment = cache.SegmentPath("key1", 0);
        Directory.CreateDirectory(Path.GetDirectoryName(segment)!);
        File.WriteAllBytes(segment, new byte[2000]);
        cache.Record(segment, 2000);

        var reopened = new TranscodeCache(_root, () => 1000);
        reopened.Initialize();
        reopened.TotalBytes.Should().Be(2000, "only the cache's own segment counts");
        reopened.PartialFilesRemoved.Should().Be(0, "a .partial that is not the cache's own stays");
        reopened.Trim(new TranscodeCachePins()).Select(v => v.Path).Should().Equal(segment);
        foreach (var path in foreign) File.Exists(path).Should().BeTrue($"{Path.GetFileName(path)} is not the cache's");
        FluentActions.Invoking(() => reopened.Record(foreign[0], 5000)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_non_empty_folder_that_is_not_a_cache_is_refused_and_a_cache_is_marked()
    {
        var fresh = Path.Combine(_root, "fresh");
        TranscodeCache.CheckRoot(fresh).Should().BeNull("a missing folder is created on first use");
        var cache = new TranscodeCache(fresh, () => 1L << 30);
        cache.Initialize();
        File.Exists(Path.Combine(fresh, TranscodeCache.MarkerFileName)).Should().BeTrue();
        TranscodeCache.CheckRoot(fresh).Should().BeNull();

        var media = Path.Combine(_root, "media");
        Directory.CreateDirectory(media);
        File.WriteAllBytes(Path.Combine(media, "Holiday (2019).mkv"), new byte[10]);
        TranscodeCache.CheckRoot(media).Should().Contain("not a Snacks transcode cache");
        FluentActions.Invoking(() => new TranscodeCache(media, () => 1).Initialize()).Should().Throw<InvalidOperationException>();

        // An install from before the marker (only the cache's own folders) is adopted and marked.
        var legacy = Path.Combine(_root, "legacy");
        Directory.CreateDirectory(Path.Combine(legacy, "r"));
        Directory.CreateDirectory(Path.Combine(legacy, "tmp"));
        TranscodeCache.CheckRoot(legacy).Should().BeNull();
        TranscodeCache.CheckRoot(Path.GetPathRoot(_root)!).Should().Contain("filesystem root");
    }

    [Fact]
    public void A_cache_path_overlapping_the_users_folders_is_refused()
    {
        var work     = Path.Combine(_root, "work");
        var config   = Path.Combine(work, "config");
        var metadata = Path.Combine(config, "media-metadata");
        var library  = Path.Combine(_root, "Movies");
        string? Problem(string cache) => MediaServerStorage.TranscodeCacheProblem(cache, metadata, work, config, [library]);

        Problem(Path.Combine(work, "transcode-cache")).Should().BeNull("the default, inside the work folder");
        Problem(work).Should().Contain("work folder");
        Problem(_root).Should().Contain("contains");
        Problem(config).Should().Contain("config folder");
        Problem(Path.Combine(config, "cache")).Should().Contain("inside the config folder");
        Problem(metadata).Should().NotBeNull();
        Problem(Path.Combine(library, "cache")).Should().Contain("inside a library folder");
        Problem(library).Should().Contain("library folder");
    }

    [Fact]
    public void Paths_outside_the_root_are_refused()
    {
        var cache = new TranscodeCache(_root, () => 100);
        FluentActions.Invoking(() => cache.Record(Path.Combine(Path.GetTempPath(), "elsewhere.m4s"), 10)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => cache.FilesDirectory("../x")).Should().Throw<ArgumentException>();
        cache.FilesDirectory("music").Should().Be(Path.Combine(_root, "f", "music"));
    }

    [Fact]
    public void The_startup_cleanup_removes_every_kind_of_scratch_file_and_nothing_else()
    {
        var root = Path.Combine(_root, "scratch-cache");
        new TranscodeCache(root, () => 1L << 30).Initialize();
        var tmp = Directory.CreateDirectory(Path.Combine(root, TranscodeCache.ScratchFolder)).FullName;
        var leftovers = new[] { ".mc_a.keys", ".mc_b.fifo", ".splitter-c" + DirectorySegmentSink.PartialSuffix, ".mc_d.sup" + DirectorySegmentSink.PartialSuffix };
        var kept = new[] { "mc_e.keys", ".mc_f.txt", "readme" };
        foreach (var name in leftovers.Concat(kept)) File.WriteAllText(Path.Combine(tmp, name), "x");
        var restarted = new TranscodeCache(root, () => 1L << 30);
        restarted.Initialize();
        restarted.PartialFilesRemoved.Should().Be(leftovers.Length);
        leftovers.Should().OnlyContain(name => !File.Exists(Path.Combine(tmp, name)));
        kept.Should().OnlyContain(name => File.Exists(Path.Combine(tmp, name)));
    }
}
