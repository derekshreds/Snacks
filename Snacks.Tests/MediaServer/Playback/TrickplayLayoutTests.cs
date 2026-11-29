using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Extras;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Trickplay layout, pure: tile geometry from the display aspect (SAR, rotation),
///     the 4K-sized 640 px tiles and their sheet grid, the tick plan on a session's timeline and the nearest-keyframe choice, the
///     content key (everything that changes a tile), the URL keys (random, never derived from public facts) and a manifest that
///     the player's <c>normalizeManifest</c> (renderer/js/player/trickplay.js, ported below) accepts. Synthetic values only.
/// </summary>
public sealed partial class TrickplayLayoutTests
{
    private static TrickplaySource Source(int width = 1920, int height = 1080, double duration = 7200, double? start = 0, int? sarNum = 1, int? sarDen = 1,
                                          int? rotation = null, string? container = "matroska", HdrFormat hdr = HdrFormat.None, int fileId = 7, long size = 1_000_000,
                                          long mtime = 638_000_000_000_000_000)
        => new(fileId, size, mtime, container, start, duration, width, height, sarNum, sarDen, rotation, hdr, hdr == HdrFormat.None ? "bt709" : "smpte2084",
               "bt709", null, true);

    /******************************************************************
     *  Geometry
     ******************************************************************/

    [Theory]
    [InlineData(1920, 1080, 1, 1, null, 640, 360, 5)]           // 16:9 → 5×5 = 3200×1800
    [InlineData(3840, 2160, 1, 1, null, 640, 360, 5)]
    [InlineData(1920, 804, 1, 1, null, 640, 268, 6)]            // 2.39:1 scope
    [InlineData(1998, 1080, 1, 1, null, 640, 346, 5)]           // 1.85:1 flat
    [InlineData(1440, 1080, 1, 1, null, 640, 480, 3)]           // 4:3
    [InlineData(720, 480, 32, 27, null, 640, 360, 5)]           // anamorphic NTSC 16:9 (SAR applied)
    [InlineData(720, 480, 8, 9, null, 640, 480, 3)]             // anamorphic NTSC 4:3
    [InlineData(1920, 1080, 1, 1, 90, 360, 640, 2)]             // a phone video shown a quarter turn
    [InlineData(1080, 1080, 1, 1, null, 640, 640, 2)]           // square
    public void Tiles_are_640_on_their_long_side_with_the_display_aspect_and_rows_fill_about_1800_px(int width, int height, int sarNum, int sarDen, int? rotation,
                                                                                                    int tileWidth, int tileHeight, int rows)
    {
        var layout = TrickplayLayout.For(Source(width, height, sarNum: sarNum, sarDen: sarDen, rotation: rotation), 0)!;
        (layout.TileWidth, layout.TileHeight).Should().Be((tileWidth, tileHeight));
        layout.Columns.Should().Be(5);
        layout.Rows.Should().Be(rows);
        (layout.TileWidth % 2, layout.TileHeight % 2).Should().Be((0, 0), "even sizes for every scaler");
        layout.SheetHeight.Should().BeLessThanOrEqualTo(1920);
    }

    [Fact]
    public void Long_titles_tick_every_10_s_and_short_ones_every_5_s_on_the_session_timeline()
    {
        var film = TrickplayLayout.For(Source(duration: 7204.68), 0)!;
        film.IntervalSeconds.Should().Be(10);
        film.Ticks.Should().Be(721, "0, 10, …, 7200 s: tile n covers [10n, 10n + 10)");
        film.Sheets.Should().Be(29, "721 tiles at 25 per sheet");

        TrickplayLayout.For(Source(duration: 15 * 60), 0)!.IntervalSeconds.Should().Be(5);
        TrickplayLayout.For(Source(duration: 20 * 60), 0)!.IntervalSeconds.Should().Be(10);

        // Direct Play of a file starting 2.5 s in: its timeline is source PTS, so it ends at 2.5 + duration.
        TrickplayLayout.For(Source(duration: 40, start: 2.5), 0)!.Ticks.Should().Be(9, "0 … 40 s at 5 s, plus the tile for 40–42.5 s");
        // An HLS session of a late MPEG-TS starts at the file (shift = its origin): exactly its own length.
        TrickplayLayout.For(Source(duration: 40, start: 3601.4, container: "mpegts"), 3601.386666)!.Ticks.Should().Be(9);
    }

    [Fact]
    public void A_file_without_a_picture_or_a_duration_has_no_layout()
    {
        TrickplayLayout.For(Source() with { HasVideo = false }, 0).Should().BeNull();
        TrickplayLayout.For(Source(duration: 0), 0).Should().BeNull();
        TrickplayLayout.For(Source() with { DurationSeconds = null }, 0).Should().BeNull();
        TrickplayLayout.For(Source(), double.NaN).Should().BeNull();
    }

    [Fact]
    public void Each_tick_shows_the_keyframe_nearest_its_target_ties_and_leads_going_to_the_earlier()
    {
        var layout = TrickplayLayout.For(Source(duration: 60), 1.0)! with { IntervalSeconds = 10, Ticks = 6 };
        // Targets 1, 11, 21, 31, 41, 51 (shift 1).
        var keyframes = new[] { 2.0, 6.0, 16.0, 26.0, 36.0, 41.0, 61.0 };
        // 1 is before the first keyframe → 2; 11 is 5 from 6 and from 16 → the earlier; 41 is a keyframe; 51 ties 41/61 → 41.
        layout.KeyframesFor(keyframes).Should().Equal(2.0, 6.0, 16.0, 26.0, 41.0, 41.0);
        // A long GOP repeats a keyframe across ticks; 21 ties 16/26 → 16.
        layout.KeyframesFor([0.0, 16.0, 26.0]).Should().Equal(0.0, 16.0, 16.0, 26.0, 26.0, 26.0);
        layout.KeyframesFor([30.0]).Should().OnlyContain(k => k == 30.0, "one keyframe shows everywhere");
    }

    /******************************************************************
     *  Keys
     ******************************************************************/

    [Fact]
    public void The_content_key_changes_with_everything_that_changes_a_tile_and_nothing_else()
    {
        var source = Source();
        var layout = TrickplayLayout.For(source, 0)!;
        var key = layout.ContentKey(source);
        key.Should().MatchRegex("^[0-9a-f]{64}$");
        TrickplayLayout.For(Source(), 0)!.ContentKey(Source()).Should().Be(key, "deterministic");

        var others = new[]
        {
            TrickplayLayout.For(Source(size: 1_000_001), 0)!.ContentKey(Source(size: 1_000_001)),                      // replaced in place
            TrickplayLayout.For(Source(mtime: 638_000_000_000_000_001), 0)!.ContentKey(Source(mtime: 638_000_000_000_000_001)),
            TrickplayLayout.For(Source(fileId: 8), 0)!.ContentKey(Source(fileId: 8)),
            TrickplayLayout.For(source, 2.5)!.ContentKey(source),                                                        // another timeline
            (layout with { TileWidth = 320 }).ContentKey(source),
            (layout with { Rows = 4 }).ContentKey(source),
            (layout with { IntervalSeconds = 5 }).ContentKey(source),
            (layout with { ToneMap = true }).ContentKey(source),
        };
        others.Should().OnlyHaveUniqueItems().And.NotContain(key);
    }

    [Fact]
    public void Sheet_keys_fit_the_players_route_and_come_only_from_the_random_asset_key()
    {
        var a = TrickplayLayout.NewUrlKey();
        var b = TrickplayLayout.NewUrlKey();
        a.Should().MatchRegex("^[0-9a-f]{64}$").And.NotBe(b, "32 random bytes each");
        var keys = Enumerable.Range(0, 40).Select(i => TrickplayLayout.SheetKey(a, i)).ToList();
        keys.Should().OnlyHaveUniqueItems().And.OnlyContain(k => TrickplayLayout.IsKey(k));
        TrickplayLayout.SheetKey(a, 3).Should().Be(keys[3], "deterministic for the asset");
        TrickplayLayout.SheetKey(b, 3).Should().NotBe(keys[3], "the same file and sheet under another asset key: another URL");

        // Nothing a client can see derives a key: the same file version, timeline and geometry (all public facts or computable
        // from them) give unrelated sheet URLs under two assets, and no sheet key equals a hash of the content key.
        var source = Source();
        var layout = TrickplayLayout.For(source, 0)!;
        var content = layout.ContentKey(source);
        layout.Manifest(a).Sheets.Should().NotIntersectWith(layout.Manifest(b).Sheets);
        keys.Should().NotContain(content).And.NotContain(TrickplayLayout.SheetKey(content, 0));

        TrickplayLayout.IsKey(a.ToUpperInvariant()).Should().BeFalse("upper case is not a key (one spelling per URL)");
        TrickplayLayout.IsKey(a[..63]).Should().BeFalse();
        TrickplayLayout.IsKey("../" + a[3..]).Should().BeFalse();
        Action bad = () => TrickplayLayout.SheetKey("not-a-key", 0);
        bad.Should().Throw<ArgumentException>();
    }

    /******************************************************************
     *  Manifest — a C# port of the player's normalizeManifest
     ******************************************************************/

    [GeneratedRegex(@"^/api/media/v1/trickplay/[A-Fa-f0-9]{64}\.jpg$")]
    private static partial Regex PlayerSheetUrl();

    /// <summary> renderer/js/player/trickplay.js <c>normalizeManifest</c>: null when unusable. </summary>
    private static (double Interval, int TileWidth, int TileHeight, int Columns, int Rows, string[] Sheets)? NormalizeManifest(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return null;
        static int? Int(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) && i > 0 ? i : null;
        double? interval = raw.TryGetProperty("intervalSeconds", out var iv) && iv.ValueKind == JsonValueKind.Number && iv.GetDouble() is var d && double.IsFinite(d) && d > 0 ? d : null;
        var (tw, th, cols, rows) = (Int(raw, "tileWidth"), Int(raw, "tileHeight"), Int(raw, "columns"), Int(raw, "rows"));
        if (interval == null || tw == null || th == null || cols == null || rows == null) return null;
        if (!raw.TryGetProperty("sheets", out var sheets) || sheets.ValueKind != JsonValueKind.Array) return null;
        var all = sheets.EnumerateArray().ToList();
        var valid = all.Where(s => s.ValueKind == JsonValueKind.String && PlayerSheetUrl().IsMatch(s.GetString()!)).Select(s => s.GetString()!).ToArray();
        if (valid.Length == 0 || valid.Length != all.Count) return null;
        return (interval.Value, tw.Value, th.Value, cols.Value, rows.Value, valid);
    }

    [Theory]
    [InlineData(1920, 1080, 7204.68)]
    [InlineData(1920, 804, 600)]
    [InlineData(720, 480, 95)]
    [InlineData(1080, 1920, 30)]
    public void Every_manifest_passes_the_players_normalizer_with_one_sheet_per_full_grid(int width, int height, double duration)
    {
        var layout = TrickplayLayout.For(Source(width, height, duration), 0)!;
        var manifest = layout.Manifest(TrickplayLayout.NewUrlKey());
        var json = JsonSerializer.SerializeToElement(manifest, Snacks.MediaServer.Api.Browse.PlayerJson.Options);
        json.TryGetProperty("timeOffsetSeconds", out _).Should().BeFalse("a session manifest has no position offset");

        var normalized = NormalizeManifest(json);
        normalized.Should().NotBeNull();
        normalized!.Value.Sheets.Should().HaveCount(layout.Sheets).And.OnlyContain(url => PlayerSheetUrl().IsMatch(url));
        (normalized.Value.Columns * normalized.Value.Rows * normalized.Value.Sheets.Length).Should().BeGreaterThanOrEqualTo(layout.Ticks);
        // The player's tileAt: the last tile is the one for the end of the title.
        var lastIndex = (int)Math.Floor((duration - 0.001) / normalized.Value.Interval);
        lastIndex.Should().BeLessThan(normalized.Value.Columns * normalized.Value.Rows * normalized.Value.Sheets.Length);

        var reference = JsonSerializer.SerializeToElement(layout.Manifest(TrickplayLayout.NewUrlKey(), 0.067), Snacks.MediaServer.Api.Browse.PlayerJson.Options);
        NormalizeManifest(reference).Should().NotBeNull("a Continue reference is the same shape (rows included) plus its offset");
        reference.GetProperty("timeOffsetSeconds").GetDouble().Should().Be(0.067);
    }

    [Fact]
    public void The_layout_round_trips_through_its_stored_parameters()
    {
        var layout = TrickplayLayout.For(Source(1920, 804, 3600, start: 0.5), 0.5)! with { ToneMap = true };
        TrickplayLayout.FromJson(layout.ToJson()).Should().Be(layout);
        TrickplayLayout.FromJson("{}").Should().BeNull();
        TrickplayLayout.FromJson("not json").Should().BeNull();
        TrickplayLayout.FromJson(null).Should().BeNull();
    }

    /******************************************************************
     *  ffmpeg argv
     ******************************************************************/

    [Fact]
    public void The_concat_script_quotes_the_path_and_names_one_entry_per_keyframe()
    {
        var text = TrickplayGenerator.ConcatList("/library/It's a test/movie.mkv", [0.021, 7.946], 0);
        text.Should().StartWith("ffconcat version 1.0\n");
        text.Should().Contain("file 'file:/library/It'\\''s a test/movie.mkv'\n");
        text.Should().Contain("inpoint 7.946000\noutpoint 7.996000\nduration 1000\n");
        Regex.Matches(text, "^file ", RegexOptions.Multiline).Should().HaveCount(2);
        TrickplayGenerator.ConcatList("/x.ts", [0.2, 601.4], 0.5).Should().Contain("inpoint 0.000000\n").And.Contain("inpoint 600.900000\n");
    }

    [Fact]
    public void The_argv_reads_keyframes_only_on_one_thread_from_local_files_and_tone_maps_hdr()
    {
        var layout = TrickplayLayout.For(Source(), 0)!;
        var args = TrickplayGenerator.Arguments("/scratch/sheet.ffconcat", layout, Source());
        string.Join(' ', args).Should().Contain("-skip_frame nokey").And.Contain("-threads 1").And.Contain("-filter_threads 1")
                              .And.Contain("-protocol_whitelist file").And.Contain("-copyts").And.EndWith("-f rawvideo -pix_fmt rgba pipe:1");
        args[args.ToList().IndexOf("-vf") + 1].Should().StartWith("scale=640:360").And.EndWith(",setsar=1,format=rgba,showinfo");

        var hdr = TrickplayLayout.For(Source(hdr: HdrFormat.Hdr10), 0)!;
        hdr.ToneMap.Should().BeTrue();
        TrickplayGenerator.Arguments("/scratch/sheet.ffconcat", hdr, Source(hdr: HdrFormat.Hdr10))
                          .Should().Contain(arg => arg.Contains("tonemap=hable") && arg.StartsWith("zscale=w=640:h=360", StringComparison.Ordinal));
    }
}
