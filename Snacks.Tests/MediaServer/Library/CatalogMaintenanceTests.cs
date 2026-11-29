using System.Diagnostics;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.FileEvents;
using Snacks.MediaServer.Library.Scanning;
using Xunit;
using Xunit.Abstractions;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary>
///     Denormalized columns and <c>CatalogItemLibrary</c> rows are maintained incrementally per transition;
///     the repair routine (<c>CatalogRollups.RecomputeAllAsync</c>) must find nothing to fix after any
///     sequence of scans, events, merges, splits and purges.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class CatalogMaintenanceTests : IDisposable
{
    private readonly LibraryHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Incremental_maintenance_equals_the_recompute_routine_after_randomized_operations()
    {
        var movies = await _h.CreateLibraryAsync(LibraryKind.Video, "movies");
        var shows  = await _h.CreateLibraryAsync(LibraryKind.Video, "tv");
        var both   = await _h.CreateLibraryAsync(LibraryKind.Video, "");   // overlapping library over the whole root
        var rng = new Random(20261028);
        var present = new List<string>();
        var gone = new List<(string Relative, FakeMedia Media)>();
        var contents = new Dictionary<string, FakeMedia>();
        var options = new LibraryScanOptions { IgnoreMissingGuard = true };

        string NewMovie()
        {
            var n = rng.Next(0, 12);
            var version = rng.Next(0, 3) switch { 0 => "", 1 => " - 720p", _ => " {edition-Extended Cut}" };
            return $"movies/Film {n:00} (20{n:00})/Film {n:00} (20{n:00}){version}.mkv";
        }
        string NewEpisode()
        {
            var show = rng.Next(0, 3);
            var season = rng.Next(0, 3);
            var episode = rng.Next(1, 5);
            var multi = rng.NextDouble() < 0.2 ? $"-E{episode + 1:00}" : "";
            return $"tv/Series {show}/Season {season}/Series {show} - S{season:00}E{episode:00}{multi}.mkv";
        }
        void Add(string relative)
        {
            if (present.Contains(relative)) return;
            var media = new FakeMedia { Duration = rng.Next(600, 6000), Height = rng.Next(0, 2) == 0 ? 1080 : 2160, Width = 1920 };
            _h.Write(relative, media);
            present.Add(relative);
            contents[relative] = media;
        }

        for (var i = 0; i < 12; i++) Add(NewMovie());
        for (var i = 0; i < 12; i++) Add(NewEpisode());
        foreach (var id in new[] { movies, shows, both }) await _h.ScanAndProbeAsync(id, options);
        (await _h.RecomputeAllAsync()).Should().Be(0);
        var user = await _h.AddUserAsync("random-viewer");

        for (var step = 0; step < 36; step++)
        {
            var op = rng.Next(0, 9);
            switch (op)
            {
                case 0: Add(NewMovie()); break;
                case 1: Add(NewEpisode()); break;
                case 2 when present.Count > 4:
                {
                    var victim = present[rng.Next(present.Count)];
                    File.Delete(_h.PathOf(victim));
                    present.Remove(victim);
                    gone.Add((victim, contents[victim]));
                    break;
                }
                case 3 when gone.Count > 0:
                {
                    var (relative, media) = gone[rng.Next(gone.Count)];
                    gone.RemoveAll(g => g.Relative == relative);
                    if (present.Contains(relative)) break;
                    _h.Write(relative, media);
                    present.Add(relative);
                    break;
                }
                case 4 when present.Count > 0:
                {
                    var from = present[rng.Next(present.Count)];
                    var to = from.StartsWith("movies/", StringComparison.Ordinal)
                        ? $"movies/Moved {step}/{Path.GetFileName(from)}"
                        : from.Replace(".mkv", ".renamed.mkv", StringComparison.Ordinal);
                    if (present.Contains(to)) break;
                    _h.Move(from, to);
                    present.Remove(from);
                    present.Add(to);
                    contents[to] = contents[from];
                    break;
                }
                case 5 when present.Count > 0:
                {
                    var target = present[rng.Next(present.Count)];
                    var media = contents[target] with { Nonce = $"edit-{step}", Height = 2160 };
                    _h.Write(target, media);
                    contents[target] = media;
                    break;
                }
                case 6:
                {
                    var movieItems = await _h.ItemsAsync(CatalogItemType.Movie);
                    if (movieItems.Count < 2) break;
                    var pair = movieItems.OrderBy(_ => rng.Next()).Take(2).ToList();
                    await using (var db = _h.Db())
                        if (!await db.UserItemStates.AnyAsync(x => x.PlayerUserId == user && x.CatalogItemId == pair[0].Id))
                            await _h.SetStateAsync(user, pair[0].Id, playCount: 1);
                    await _h.Identity.MergeItemsAsync(pair[0].Id, pair[1].Id);
                    break;
                }
                case 7:
                {
                    await using var db = _h.Db();
                    var link = await db.CatalogItemFiles.AsNoTracking()
                        .Join(db.CatalogItems, l => l.CatalogItemId, i => i.Id, (l, i) => new { l.LibraryFileId, l.CatalogItemId, i.Type })
                        .Where(x => x.Type == CatalogItemType.Movie).OrderBy(x => x.LibraryFileId).ToListAsync();
                    var others = await db.CatalogItems.AsNoTracking().Where(i => i.Type == CatalogItemType.Movie).Select(i => i.Id).ToListAsync();
                    if (link.Count == 0 || others.Count < 2) break;
                    var pick = link[rng.Next(link.Count)];
                    var to = others.First(o => o != pick.CatalogItemId);
                    await _h.Identity.SplitFileAsync(pick.LibraryFileId, pick.CatalogItemId, to);
                    break;
                }
                case 8 when present.Count > 0:
                {
                    var source = present[rng.Next(present.Count)];
                    var output = source.Replace(".mkv", $" [snacks].{step}.mkv", StringComparison.Ordinal);
                    _h.Write(output, contents[source] with { Nonce = $"out-{step}" });
                    await _h.Events.HandleAsync(new MediaFileEvent(MediaFileEventKind.OutputProduced, _h.PathOf(source), _h.PathOf(output), DateTime.UtcNow),
                                                CancellationToken.None);
                    present.Add(output);
                    contents[output] = contents[source];
                    break;
                }
            }

            foreach (var id in new[] { movies, shows, both }.OrderBy(_ => rng.Next()))
                await _h.ScanAndProbeAsync(id, options);
            (await _h.RecomputeAllAsync()).Should().Be(0, $"step {step} (op {op}) left the rollups exact");
        }

        _h.Time.Offset = TimeSpan.FromDays(45);
        foreach (var id in new[] { movies, shows, both }) await _h.ScanAndProbeAsync(id, options);
        (await _h.RecomputeAllAsync()).Should().Be(0, "after purge");
        await using var check = _h.Db();
        (await check.LibraryFiles.CountAsync(f => f.MissingSince != null)).Should().Be(0);
        (await check.CatalogItems.CountAsync(i => i.Type == CatalogItemType.Movie && i.IsAvailable)).Should().BeGreaterThan(0);
    }
}

/// <summary> A no-change rescan of a large synthetic library writes nothing and stays fast. </summary>
[Collection("EnvConfigOverrides")]
public sealed class ScanPerformanceTests(ITestOutputHelper output) : IDisposable
{
    private readonly LibraryHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task A_no_change_rescan_of_a_large_library_writes_nothing_and_stays_fast()
    {
        // SNACKS_PERF_FILES=20000 reproduces the design's 20k-file target; the default keeps CI quick.
        var target = int.TryParse(Environment.GetEnvironmentVariable("SNACKS_PERF_FILES"), out var n) && n > 0 ? n : 4000;
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        var written = 0;
        for (var show = 0; written < target / 2; show++)
            for (var season = 1; season <= 5 && written < target / 2; season++)
                for (var episode = 1; episode <= 10 && written < target / 2; episode++, written++)
                    _h.Write($"tv/Series {show:000}/Season {season}/Series {show:000} - S{season:00}E{episode:00}.mkv");
        for (var movie = 0; written < target; movie++, written++)
            _h.Write($"movies/Film {movie:00000} ({1950 + movie % 70})/Film {movie:00000} ({1950 + movie % 70}).mkv");
        _h.WriteText("movies/Film 00001 (1951)/Film 00001 (1951).en.srt");

        _h.Writes.Reset();
        _h.Writes.Enabled = true;
        _h.Writes.CaptureAll = Environment.GetEnvironmentVariable("SNACKS_PERF_COMMANDS") == "1";
        var initial = Stopwatch.StartNew();
        var first = await _h.ScanAsync(library);
        initial.Stop();
        _h.Writes.Enabled = false;
        var firstCommands = _h.Writes.Commands;
        first.Counts.FilesAdded.Should().Be(target);
        output.WriteLine($"first import: {firstCommands} commands, {firstCommands / (double)target:0.00} per file");
        // One INSERT per row (file, membership, link, item, availability row) plus the leaf's rollup UPDATE and a
        // sibling lookup per new title: no per-file root, season, episode or link-existence queries (was ~10).
        firstCommands.Should().BeLessThan(8 * target, "the first import batches its lookups");
        if (Environment.GetEnvironmentVariable("SNACKS_PERF_COMMANDS") == "1")
            foreach (var group in _h.Writes.All.GroupBy(t => t.Replace("\n", " ")[..Math.Min(70, t.Length)]).OrderByDescending(g => g.Count()).Take(25))
                output.WriteLine($"{group.Count(),7}  {group.Key}");

        _h.Writes.Reset();
        _h.Writes.Enabled = true;
        var clock = Stopwatch.StartNew();
        var second = await _h.ScanAsync(library);
        clock.Stop();
        _h.Writes.Enabled = false;

        output.WriteLine($"{target} files: first scan {initial.Elapsed.TotalSeconds:0.00} s, no-change rescan {clock.Elapsed.TotalSeconds:0.00} s, " +
                         $"{_h.Writes.Commands} commands, {_h.Writes.Writes.Count} writes");
        second.Counts.FilesSeen.Should().Be(target);
        (second.Counts.FilesAdded + second.Counts.FilesChanged + second.Counts.FilesMissing + second.Counts.FilesRebound).Should().Be(0);
        _h.Writes.Writes.Should().ContainSingle("only the library's last-scan bookkeeping row is written")
            .Which.Should().Contain("\"Libraries\"");
        _h.Writes.Commands.Should().BeLessThan(20, "the known files load once; no per-file queries");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(target <= 5000 ? 10 : 30));
    }
}
