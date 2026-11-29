using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Library.Scanning;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary>
///     The scanner over real temp folders: transitions, two phases, stability,
///     the missing-file guard, purge, versions, multi-episode files and rebinding.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class LibraryScannerTests : IDisposable
{
    private readonly LibraryHarness _h = new();

    public void Dispose() => _h.Dispose();

    /******************************************************************
     *  Transitions
     ******************************************************************/

    [Fact]
    public async Task Insert_no_change_modify_missing_return_and_purge_transitions()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Alpha Film (2001)/Alpha Film (2001).mkv", new FakeMedia { Duration = 5400 });
        _h.Write("Beta Film (2002)/Beta Film (2002).mkv", new FakeMedia { Duration = 6000 });

        // Insert.
        var first = await _h.ScanAndProbeAsync(library);
        first.Counts.FilesAdded.Should().Be(2);
        var alpha = await _h.FileAsync("Alpha Film (2001)/Alpha Film (2001).mkv");
        alpha.DurationSeconds.Should().Be(5400);
        alpha.ProbedAt.Should().NotBeNull();
        alpha.NextProbeAt.Should().BeNull();
        alpha.Fingerprint.Should().NotBeNull();
        var movies = await _h.ItemsAsync(CatalogItemType.Movie);
        movies.Select(m => m.Title).Should().BeEquivalentTo("Alpha Film", "Beta Film");
        movies.Should().OnlyContain(m => m.IsAvailable && m.LeafCount == 1 && m.DefaultFileId != null && m.DurationSeconds > 0);

        // No change: nothing is written to files/items.
        _h.Writes.Enabled = true;
        var second = await _h.ScanAndProbeAsync(library);
        _h.Writes.Enabled = false;
        second.Counts.Should().BeEquivalentTo(new LibraryScanCounts { FilesSeen = 2 });
        _h.Writes.Writes.Should().OnlyContain(w => w.Contains("\"Libraries\""), "only the scan bookkeeping row is written");
        _h.Writes.Writes.Should().HaveCount(1);
        _h.Probe.Calls.Should().HaveCount(2, "unchanged files are never re-probed");

        // Modify: new content in place → same row, re-probed, same item.
        _h.Write("Alpha Film (2001)/Alpha Film (2001).mkv", new FakeMedia { Duration = 5401 });
        var third = await _h.ScanAndProbeAsync(library);
        third.Counts.FilesChanged.Should().Be(1);
        var alphaAfter = await _h.FileAsync("Alpha Film (2001)/Alpha Film (2001).mkv");
        alphaAfter.Id.Should().Be(alpha.Id);
        alphaAfter.DurationSeconds.Should().Be(5401);
        (await _h.ItemsOfFileAsync(alpha.Id)).Should().Equal(await _h.ItemsOfFileAsync(alphaAfter.Id));

        // Missing (1 of 2 = 50 % → needs the guard override).
        var betaPath = _h.PathOf("Beta Film (2002)/Beta Film (2002).mkv");
        var parked = Path.Combine(_h.WorkDir, "parked.mkv");
        File.Move(betaPath, parked);
        var guarded = await _h.ScanAsync(library);
        guarded.GuardTripped.Should().BeTrue();
        (await _h.FileAsync("Beta Film (2002)/Beta Film (2002).mkv")).MissingSince.Should().BeNull("the guard refused the change");
        var missing = await _h.ScanAsync(library, new LibraryScanOptions { IgnoreMissingGuard = true });
        missing.Counts.FilesMissing.Should().Be(1);
        var beta = await _h.FileAsync("Beta Film (2002)/Beta Film (2002).mkv");
        beta.MissingSince.Should().NotBeNull();
        var betaMovie = (await _h.ItemsAsync(CatalogItemType.Movie)).Single(m => m.Title == "Beta Film");
        betaMovie.IsAvailable.Should().BeFalse();
        betaMovie.DefaultFileId.Should().BeNull();
        await using (var db = _h.Db())
            (await db.CatalogItemLibraries.AnyAsync(l => l.CatalogItemId == betaMovie.Id)).Should().BeFalse();

        // Return.
        File.Move(parked, betaPath);
        var back = await _h.ScanAsync(library);
        back.Counts.FilesReturned.Should().Be(1);
        (await _h.FileAsync("Beta Film (2002)/Beta Film (2002).mkv")).Id.Should().Be(beta.Id);
        (await _h.ItemAsync(betaMovie.Id)).IsAvailable.Should().BeTrue();

        // Purge: missing beyond the grace period, then the file-less, state-less item.
        File.Move(betaPath, parked);
        await _h.ScanAsync(library, new LibraryScanOptions { IgnoreMissingGuard = true });
        _h.Time.Offset = TimeSpan.FromDays(31);
        var purge = await _h.ScanAsync(library);
        purge.Counts.FilesPurged.Should().Be(1);
        purge.Counts.ItemsPurged.Should().Be(1);
        await using (var db = _h.Db())
        {
            (await db.LibraryFiles.AnyAsync(f => f.Id == beta.Id)).Should().BeFalse();
            (await db.CatalogItems.AnyAsync(i => i.Id == betaMovie.Id)).Should().BeFalse();
        }
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Purge_keeps_items_with_user_state_and_history()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Gamma (2003)/Gamma (2003).mkv");
        _h.Write("Delta (2004)/Delta (2004).mkv");
        _h.Write("Keep (2005)/Keep (2005).mkv");
        await _h.ScanAndProbeAsync(library);
        var gamma = (await _h.ItemsAsync(CatalogItemType.Movie)).Single(m => m.Title == "Gamma");
        var delta = (await _h.ItemsAsync(CatalogItemType.Movie)).Single(m => m.Title == "Delta");
        var user = await _h.AddUserAsync("viewer-a");
        await _h.SetStateAsync(user, gamma.Id, playCount: 3, completed: true);
        await using (var db = _h.Db())
        {
            db.PlaybackHistory.Add(new PlaybackHistory { PlayerUserId = user, CatalogItemId = delta.Id, TitleSnapshot = "Delta", StartedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        File.Delete(_h.PathOf("Gamma (2003)/Gamma (2003).mkv"));
        File.Delete(_h.PathOf("Delta (2004)/Delta (2004).mkv"));
        await _h.ScanAsync(library, new LibraryScanOptions { IgnoreMissingGuard = true });
        _h.Time.Offset = TimeSpan.FromDays(40);
        var purge = await _h.ScanAsync(library);

        purge.Counts.FilesPurged.Should().Be(2);
        purge.Counts.ItemsPurged.Should().Be(0, "state and history pin their items");
        (await _h.ItemAsync(gamma.Id)).IsAvailable.Should().BeFalse();
        await using var check = _h.Db();
        (await check.UserItemStates.CountAsync()).Should().Be(1);
        (await check.PlaybackHistory.CountAsync()).Should().Be(1);
    }

    /******************************************************************
     *  Two phases, stability
     ******************************************************************/

    [Fact]
    public async Task Phase_one_makes_video_browsable_before_any_probe_finishes()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Show Name/Season 1/Show Name - S01E01 - Pilot.mkv");
        _h.Write("Lone Movie (2010)/Lone Movie (2010).mkv");
        _h.Probe.Gate = new TaskCompletionSource();

        var result = await _h.ScanAsync(library);   // phase 1 only; probes would block

        result.ProbesPending.Should().BeTrue();
        _h.Probe.Calls.Should().BeEmpty();
        var episode = (await _h.ItemsAsync(CatalogItemType.Episode)).Single();
        episode.Title.Should().Be("Pilot");
        episode.IsAvailable.Should().BeTrue();
        var show = (await _h.ItemsAsync(CatalogItemType.Show)).Single();
        show.IsAvailable.Should().BeTrue();
        show.LeafCount.Should().Be(1);
        (await _h.ItemsAsync(CatalogItemType.Movie)).Single().IsAvailable.Should().BeTrue();

        var probing = _h.Probes.ProbeDueAsync(library, CancellationToken.None);
        _h.Probe.Gate.SetResult();
        (await probing).Should().Be(2);
        (await _h.FileAsync("Lone Movie (2010)/Lone Movie (2010).mkv")).DurationSeconds.Should().Be(120);
    }

    [Fact]
    public async Task Young_files_are_rechecked_and_still_changing_files_are_deferred()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Settled (2011)/Settled (2011).mkv", age: TimeSpan.FromSeconds(5));
        var growing = _h.Write("Copying (2012)/Copying (2012).mkv", age: TimeSpan.FromSeconds(1));

        // Keep touching the growing file while the scan waits for its re-check.
        using var cts = new CancellationTokenSource();
        var writer = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                File.AppendAllText(growing, " ");
                await Task.Delay(20);
            }
        });
        var result = await _h.ScanAsync(library);
        await cts.CancelAsync();
        await writer;

        result.Counts.FilesAdded.Should().Be(1, "the young but stable file is indexed after the re-check");
        result.Counts.FilesDeferred.Should().Be(1);
        result.DeferredFolders.Should().ContainSingle().Which.Should().EndWith("Copying (2012)");
        (await _h.ItemsAsync(CatalogItemType.Movie)).Select(m => m.Title).Should().Equal("Settled");
    }

    /******************************************************************
     *  Missing-file guard
     ******************************************************************/

    [Fact]
    public async Task Empty_or_absent_roots_never_mark_files_missing()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video, "movies-a", "movies-b");
        _h.Write("movies-a/One (2001)/One (2001).mkv");
        _h.Write("movies-b/Two (2002)/Two (2002).mkv");
        await _h.ScanAsync(library);

        // An unmounted share shows up as an empty directory, or not at all.
        Directory.Delete(_h.PathOf("movies-a"), recursive: true);
        Directory.CreateDirectory(_h.PathOf("movies-a"));
        Directory.Delete(_h.PathOf("movies-b"), recursive: true);
        var result = await _h.ScanAsync(library, new LibraryScanOptions { IgnoreMissingGuard = true });

        result.Counts.FilesMissing.Should().Be(0);
        result.Warnings.Should().HaveCount(2);
        result.Warnings.Should().Contain(w => w.Contains("empty")).And.Contain(w => w.Contains("not found"));
        await using var db = _h.Db();
        (await db.LibraryFiles.CountAsync(f => f.MissingSince != null)).Should().Be(0);
    }

    [Fact]
    public async Task More_than_the_guard_percent_going_missing_changes_nothing()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        for (var i = 0; i < 10; i++) _h.Write($"Film {i:00} (20{i:00})/Film {i:00} (20{i:00}).mkv");
        await _h.ScanAsync(library);

        // 2 of 10 = 20 % is allowed (the guard trips only above the limit) …
        File.Delete(_h.PathOf("Film 00 (2000)/Film 00 (2000).mkv"));
        File.Delete(_h.PathOf("Film 01 (2001)/Film 01 (2001).mkv"));
        _h.Write("Newcomer (2030)/Newcomer (2030).mkv");
        var allowed = await _h.ScanAsync(library);
        allowed.GuardTripped.Should().BeFalse();
        allowed.Counts.FilesMissing.Should().Be(2);

        // … 3 of the remaining 9 (33 %) is not: no missing marks and no other change either.
        for (var i = 2; i < 5; i++) File.Delete(_h.PathOf($"Film {i:00} (20{i:00})/Film {i:00} (20{i:00}).mkv"));
        _h.Write("Another (2031)/Another (2031).mkv");
        var refused = await _h.ScanAsync(library);
        refused.GuardTripped.Should().BeTrue();
        refused.Warnings.Should().ContainSingle(w => w.Contains("guard"));
        await using var db = _h.Db();
        (await db.LibraryFiles.CountAsync(f => f.MissingSince != null)).Should().Be(2);
        (await db.CatalogItems.AnyAsync(i => i.Title == "Another")).Should().BeFalse();
        (await db.Libraries.SingleAsync()).LastScanWarning.Should().Contain("guard");
    }

    /******************************************************************
     *  Versions, editions, multi-episode files
     ******************************************************************/

    [Fact]
    public async Task Versions_link_to_one_item_and_the_default_is_the_best_available()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Epsilon (2015)/Epsilon (2015) - 1080p.mkv", new FakeMedia { Width = 1920, Height = 1080, Bitrate = 9_000_000 });
        _h.Write("Epsilon (2015)/Epsilon (2015) - 2160p.mkv", new FakeMedia { Width = 3840, Height = 2160, Hdr = HdrFormat.Hdr10, Channels = 6 });
        _h.Write("Epsilon (2015)/Epsilon (2015) {edition-Extended Cut}.mkv", new FakeMedia { Width = 1920, Height = 1080, Bitrate = 4_000_000 });
        await _h.ScanAndProbeAsync(library);

        var movie = (await _h.ItemsAsync(CatalogItemType.Movie)).Single();
        await using var db = _h.Db();
        var files = await db.CatalogItemFiles.Where(l => l.CatalogItemId == movie.Id).Select(l => l.LibraryFileId).ToListAsync();
        files.Should().HaveCount(3);
        var uhd = await _h.FileAsync("Epsilon (2015)/Epsilon (2015) - 2160p.mkv");
        movie.DefaultFileId.Should().Be(uhd.Id);
        ((Snacks.MediaServer.Library.Cataloging.CatalogBadges)movie.BadgesMask).Should().HaveFlag(Snacks.MediaServer.Library.Cataloging.CatalogBadges.FourK)
            .And.HaveFlag(Snacks.MediaServer.Library.Cataloging.CatalogBadges.Hdr10)
            .And.HaveFlag(Snacks.MediaServer.Library.Cataloging.CatalogBadges.Surround51);
        (await _h.FileAsync("Epsilon (2015)/Epsilon (2015) {edition-Extended Cut}.mkv")).Edition.Should().NotBeNull();

        // The best version goes missing: the default falls back to the next best.
        File.Delete(uhd.Path);
        await _h.ScanAsync(library, new LibraryScanOptions { IgnoreMissingGuard = true });
        var after = await _h.ItemAsync(movie.Id);
        after.DefaultFileId.Should().Be((await _h.FileAsync("Epsilon (2015)/Epsilon (2015) - 1080p.mkv")).Id);
        after.IsAvailable.Should().BeTrue();
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_snacks_reencode_beside_its_source_becomes_a_version_of_the_same_item()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Zeta (2016)/Zeta (2016).mkv");
        await _h.ScanAndProbeAsync(library);
        var movie = (await _h.ItemsAsync(CatalogItemType.Movie)).Single();

        _h.Write("Zeta (2016)/Zeta (2016) [snacks].mkv", age: TimeSpan.FromHours(2));
        await _h.ScanAndProbeAsync(library);

        (await _h.ItemsAsync(CatalogItemType.Movie)).Should().ContainSingle();
        var output = await _h.FileAsync("Zeta (2016)/Zeta (2016) [snacks].mkv");
        (await _h.ItemsOfFileAsync(output.Id)).Should().Equal(movie.Id);
    }

    [Fact]
    public async Task A_fresh_unannounced_snacks_file_is_deferred()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Eta (2017)/Eta (2017).mkv");
        _h.Write("Eta (2017)/Eta (2017) [snacks].mkv", age: TimeSpan.FromMinutes(3));
        var result = await _h.ScanAsync(library);
        result.Counts.FilesAdded.Should().Be(1);
        result.Counts.FilesDeferred.Should().Be(1);
    }

    [Fact]
    public async Task A_multi_episode_file_links_to_every_episode_it_covers()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Example Show/Season 1/Example Show - S01E01-E02.mkv");
        _h.Write("Example Show/Season 1/Example Show - S01E03.mkv");
        await _h.ScanAndProbeAsync(library);

        var episodes = await _h.ItemsAsync(CatalogItemType.Episode);
        episodes.Select(e => e.Index).Should().BeEquivalentTo([1, 2, 3]);
        var multi = await _h.FileAsync("Example Show/Season 1/Example Show - S01E01-E02.mkv");
        (await _h.ItemsOfFileAsync(multi.Id)).Should().HaveCount(2);
        var season = (await _h.ItemsAsync(CatalogItemType.Season)).Single();
        season.LeafCount.Should().Be(3);
        (await _h.ItemsAsync(CatalogItemType.Show)).Single().LeafCount.Should().Be(3);
        episodes.Should().OnlyContain(e => e.DefaultFileId != null);
    }

    [Fact]
    public async Task Sidecar_subtitles_are_discovered_on_every_scan_without_reprobing()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Theta (2018)/Theta (2018).mkv");
        await _h.ScanAndProbeAsync(library);
        (await _h.FileAsync("Theta (2018)/Theta (2018).mkv")).SubtitleStreamsJson.Should().BeNull();

        _h.WriteText("Theta (2018)/Theta (2018).en.forced.srt");
        await _h.ScanAndProbeAsync(library);
        var file = await _h.FileAsync("Theta (2018)/Theta (2018).mkv");
        var subtitles = StoredJson.DeserializeList<StoredSubtitleStream>(file.SubtitleStreamsJson);
        subtitles.Should().ContainSingle(s => s.Source == "sidecar" && s.Language == "eng" && s.Forced);
        file.SidecarSignature.Should().NotBe(0);
        _h.Probe.Calls.Should().HaveCount(1, "a sidecar change is not a content change");
    }

    /******************************************************************
     *  Rebinding
     ******************************************************************/

    [Fact]
    public async Task A_moved_and_renamed_file_is_rebound_by_fingerprint_keeping_its_id_and_state()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Iota (2019)/Iota.2019.1080p.mkv");
        for (var i = 0; i < 9; i++) _h.Write($"Other {i} (2000)/Other {i} (2000).mkv");
        await _h.ScanAndProbeAsync(library);
        var file = await _h.FileAsync("Iota (2019)/Iota.2019.1080p.mkv");
        var movie = (await _h.ItemsOfFileAsync(file.Id)).Single();
        var user = await _h.AddUserAsync("viewer-b");
        await _h.SetStateAsync(user, movie, playCount: 2, position: 600, lastFileId: file.Id);

        _h.Move("Iota (2019)/Iota.2019.1080p.mkv", "Archive/Iota (2019) Remastered Name.mkv");
        var result = await _h.ScanAndProbeAsync(library);

        result.Counts.FilesRebound.Should().Be(1);
        result.Counts.FilesAdded.Should().Be(0);
        var moved = await _h.FileAsync("Archive/Iota (2019) Remastered Name.mkv");
        moved.Id.Should().Be(file.Id);
        moved.MissingSince.Should().BeNull();
        (await _h.ItemsOfFileAsync(moved.Id)).Should().Equal(movie);
        await using var db = _h.Db();
        var state = await db.UserItemStates.SingleAsync();
        (state.CatalogItemId, state.LastFileId, state.PlayCount).Should().Be((movie, file.Id, 2));
    }

    [Fact]
    public async Task A_container_change_without_an_event_is_rebound_by_base_name_and_duration()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Kappa (2020)/Kappa (2020).mkv", new FakeMedia { Duration = 3600.0 });
        for (var i = 0; i < 9; i++) _h.Write($"Other {i} (2000)/Other {i} (2000).mkv");
        await _h.ScanAndProbeAsync(library);
        var original = await _h.FileAsync("Kappa (2020)/Kappa (2020).mkv");

        File.Delete(original.Path);
        _h.Write("Kappa (2020)/Kappa (2020).mp4", new FakeMedia { Duration = 3601.5 });   // re-encode: new bytes, same duration
        var result = await _h.ScanAndProbeAsync(library);

        result.Counts.FilesRebound.Should().Be(1);
        (await _h.FileAsync("Kappa (2020)/Kappa (2020).mp4")).Id.Should().Be(original.Id);
    }

    [Fact]
    public async Task Two_different_files_with_the_same_basename_swapped_in_one_directory_never_inherit_each_others_state()
    {
        // Generic names in one folder: clip.mkv (A, 100 s) and clip.mp4 (B, 40 s) take turns.
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        for (var i = 0; i < 9; i++) _h.Write($"Other {i} (2000)/Other {i} (2000).mkv");
        var a = new FakeMedia { Duration = 100 };
        var b = new FakeMedia { Duration = 40 };
        _h.Write("Clips/clip.mkv", a);
        await _h.ScanAndProbeAsync(library);
        var fileA = await _h.FileAsync("Clips/clip.mkv");
        var itemA = (await _h.ItemsOfFileAsync(fileA.Id)).Single();
        var user = await _h.AddUserAsync("viewer-c");
        await _h.SetStateAsync(user, itemA, playCount: 5, completed: true, lastFileId: fileA.Id);

        // Swap: A leaves, B arrives under the same base name.
        File.Delete(fileA.Path);
        _h.Write("Clips/clip.mp4", b);
        await _h.ScanAndProbeAsync(library);
        var fileB = await _h.FileAsync("Clips/clip.mp4");
        fileB.Id.Should().NotBe(fileA.Id, "a different duration is different content: no rebind onto A's row");
        (await _h.FileAsync("Clips/clip.mkv")).MissingSince.Should().NotBeNull();

        // Swap back: A returns, B leaves.
        File.Delete(fileB.Path);
        _h.Write("Clips/clip.mkv", a with { });
        await _h.ScanAndProbeAsync(library, new LibraryScanOptions { IgnoreMissingGuard = true });
        (await _h.FileAsync("Clips/clip.mkv")).Id.Should().Be(fileA.Id, "A's own row returns");
        (await _h.FileAsync("Clips/clip.mp4")).MissingSince.Should().NotBeNull();

        await using var db = _h.Db();
        var states = await db.UserItemStates.AsNoTracking().ToListAsync();
        states.Should().ContainSingle();
        states[0].LastFileId.Should().Be(fileA.Id, "B's row never became A's file");
        await using var db2 = _h.Db();
        (await db2.PlaybackHistory.CountAsync()).Should().Be(0);
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_targeted_folder_rescan_only_touches_that_folder()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Pi (2023)/Pi (2023).mkv");
        _h.Write("Rho (2024)/Rho (2024).mkv");
        await _h.ScanAsync(library);

        _h.Write("Pi (2023)/Pi (2023) - 2160p.mkv");
        File.Delete(_h.PathOf("Rho (2024)/Rho (2024).mkv"));   // outside the scope: left alone
        var scoped = await _h.ScanAsync(library, new LibraryScanOptions { Folder = _h.PathOf("Pi (2023)") });
        scoped.Counts.FilesAdded.Should().Be(1);
        scoped.Counts.FilesMissing.Should().Be(0);
        (await _h.FileAsync("Rho (2024)/Rho (2024).mkv")).MissingSince.Should().BeNull();

        // A rescan of a folder that was deleted (its root still reachable) marks its files missing.
        Directory.Delete(_h.PathOf("Pi (2023)"), recursive: true);
        var gone = await _h.ScanAsync(library, new LibraryScanOptions { Folder = _h.PathOf("Pi (2023)"), IgnoreMissingGuard = true });
        gone.Counts.FilesMissing.Should().Be(2);
        (await _h.ScanAsync(library, new LibraryScanOptions { Folder = "/not/in/the/library" })).Error.Should().Contain("not inside");
    }

    [Fact]
    public async Task Moving_a_title_out_of_the_library_folders_drops_its_membership()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video, "movies");
        _h.Write("movies/Lambda (2021)/Lambda (2021).mkv");
        await _h.ScanAsync(library);
        var file = await _h.FileAsync("movies/Lambda (2021)/Lambda (2021).mkv");

        // Re-point the library at another folder: the old file is outside it now.
        Directory.CreateDirectory(_h.PathOf("films"));
        _h.Write("films/Mu (2022)/Mu (2022).mkv");
        await using (var db = _h.Db())
        {
            var row = await db.Libraries.SingleAsync();
            row.FoldersJson = LibraryFolders.Serialize([_h.PathOf("films")]);
            await db.SaveChangesAsync();
        }
        await _h.ScanAsync(library, new LibraryScanOptions { IgnoreMissingGuard = true });

        await using var check = _h.Db();
        (await check.LibraryFileMembers.AnyAsync(m => m.LibraryFileId == file.Id)).Should().BeFalse();
        (await check.LibraryFiles.SingleAsync(f => f.Id == file.Id)).MissingSince.Should().NotBeNull("a file in no library is unavailable");
        (await check.CatalogItems.SingleAsync(i => i.Title == "Lambda")).IsAvailable.Should().BeFalse();
    }

    /******************************************************************
     *  A shorter probe restarts resume points past the new end
     ******************************************************************/

    [Fact]
    public async Task A_file_probed_shorter_than_before_restarts_resume_points_past_its_new_end()
    {
        using var h = new LibraryHarness();
        var library = await h.CreateLibraryAsync(LibraryKind.Video, "");
        h.Write("Dune (2021)/Dune (2021).mkv", new FakeMedia { Duration = 180 });
        await h.ScanAndProbeAsync(library);
        var file  = await h.FileAsync("Dune (2021)/Dune (2021).mkv");
        var movie = (await h.ItemsOfFileAsync(file.Id)).Single();
        var past = await h.AddUserAsync("past");
        var early = await h.AddUserAsync("early");
        var unknown = await h.AddUserAsync("unknown");
        await h.SetStateAsync(past, movie, position: 100, lastFileId: file.Id);
        await h.SetStateAsync(early, movie, position: 30, lastFileId: file.Id);
        await h.SetStateAsync(unknown, movie, position: 120);              // no version recorded: the default (this file) resumes

        // Another cut replaced at the same path: 60 s long.
        h.Write("Dune (2021)/Dune (2021).mkv", new FakeMedia { Duration = 60 }, age: TimeSpan.FromMinutes(90));
        await h.ScanAndProbeAsync(library);
        (await h.FileAsync("Dune (2021)/Dune (2021).mkv")).DurationSeconds.Should().Be(60);

        await using var db = h.Db();
        var states = await db.UserItemStates.AsNoTracking().Where(s => s.CatalogItemId == movie).ToDictionaryAsync(s => s.PlayerUserId, s => s.PositionSeconds);
        states[past].Should().Be(0, "100 s is past the new 60 s end: Resume would have restarted at 0 behind a progress over 100 %");
        states[unknown].Should().Be(0);
        states[early].Should().Be(30, "a position inside the new cut stays");
    }
}
