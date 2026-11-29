using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library;
using Snacks.MediaServer.Library.Identity;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary> Library CRUD, status, scan triggers, change notifications and the DB-backed identity hints. </summary>
[Collection("EnvConfigOverrides")]
public sealed class MediaLibraryServiceTests : IDisposable
{
    private readonly LibraryHarness _h = new();

    public void Dispose() => _h.Dispose();

    private LibraryScanService Scans => _h.Services.GetRequiredService<LibraryScanService>();

    [Fact]
    public async Task Create_validates_folders_with_the_transcoders_path_rules()
    {
        Directory.CreateDirectory(_h.PathOf("movies/sub"));
        var outside = Directory.CreateTempSubdirectory("snacks-outside-").FullName;
        try
        {
            var bad = await _h.Libraries.CreateAsync(new LibraryDraft("", LibraryKind.Video,
                ["relative/path", outside, _h.PathOf("missing"), _h.PathOf("movies"), _h.PathOf("movies/sub")], ScanIntervalMinutes: 3));
            bad.Succeeded.Should().BeFalse();
            bad.Errors.Should().Contain(e => e.Contains("Name"))
               .And.Contain(e => e.Contains("absolute"))
               .And.Contain(e => e.Contains("outside the folders"))
               .And.Contain(e => e.Contains("does not exist"))
               .And.Contain(e => e.Contains("overlaps"))
               .And.Contain(e => e.Contains("Scan interval"));

            var good = await _h.Libraries.CreateAsync(new LibraryDraft(" Movies ", LibraryKind.Video, [_h.PathOf("movies") + Path.DirectorySeparatorChar]));
            good.Succeeded.Should().BeTrue();
            good.Library!.Name.Should().Be("Movies");
            good.Library.Folders.Should().Equal(_h.PathOf("movies"));
            good.Library.ScanIntervalMinutes.Should().Be(360, "the settings default");
            Scans.Pending.Should().ContainSingle(r => r.LibraryId == good.Library.Id && r.Folder == null, "creation queues the first scan");

            var kindChange = await _h.Libraries.UpdateAsync(good.Library.Id, new LibraryDraft("Movies", LibraryKind.Music, [_h.PathOf("movies")]));
            kindChange.Errors.Should().ContainSingle(e => e.Contains("kind"));
            (await _h.Libraries.ListAsync()).Should().ContainSingle();
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task Deleting_a_library_makes_its_files_unavailable_but_keeps_items_and_state()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Alpha (2001)/Alpha (2001).mkv");
        await _h.ScanAndProbeAsync(library);
        var movie = (await _h.ItemsAsync(CatalogItemType.Movie)).Single();
        var user = await _h.AddUserAsync("viewer-d");
        await _h.SetStateAsync(user, movie.Id, playCount: 2);

        (await _h.Libraries.DeleteAsync(library)).Should().BeTrue();
        (await _h.Libraries.DeleteAsync(library)).Should().BeFalse();

        await using var db = _h.Db();
        (await db.LibraryFiles.SingleAsync()).MissingSince.Should().NotBeNull();
        var item = await db.CatalogItems.SingleAsync(i => i.Id == movie.Id);
        item.IsAvailable.Should().BeFalse();
        (await db.CatalogItemLibraries.CountAsync()).Should().Be(0);
        (await db.UserItemStates.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Status_reports_activity_counts_and_change_notifications_carry_the_revision()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Beta (2002)/Beta (2002).mkv");
        _h.Write("Show/Season 1/Show - S01E01.mkv");
        var changes = new List<LibraryChange>();
        _h.Services.GetRequiredService<LibraryChangeNotifier>().Changed += changes.Add;
        var statusChanges = 0;
        _h.Services.GetRequiredService<LibraryStatusService>().Changed += _ => statusChanges++;

        await _h.ScanAsync(library);
        var pending = (await _h.Libraries.GetStatusAsync(library))!;
        pending.State.Should().Be(LibraryActivity.Probing);
        pending.ProbePending.Should().Be(2);
        pending.ItemsFound.Should().Be(2, "one movie and one show");
        pending.ItemsMatched.Should().Be(0);
        pending.Counts.FilesAdded.Should().Be(2);
        statusChanges.Should().BeGreaterThan(0);

        await _h.Probes.ProbeDueAsync(null, CancellationToken.None);
        var idle = (await _h.Libraries.GetStatusAsync(library))!;
        idle.State.Should().Be(LibraryActivity.Idle);
        idle.ProbePending.Should().Be(0);

        changes.Should().NotBeEmpty().And.OnlyContain(c => c.LibraryId == library);
        changes.Select(c => c.Revision).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        var info = (await _h.Libraries.GetAsync(library))!;
        info.Revision.Should().Be(changes[^1].Revision);
        info.LastScanCompletedAt.Should().NotBeNull();
        changes.SelectMany(c => c.ItemIds).Should().NotBeEmpty();

        _h.Services.GetRequiredService<LibraryStatusService>().SetMatching(library, true, DateTime.UtcNow);
        (await _h.Libraries.GetStatusAsync(library))!.State.Should().Be(LibraryActivity.Matching);
        (await _h.Libraries.GetStatusAsync(9999)).Should().BeNull();
    }

    [Fact]
    public async Task Scan_requests_coalesce_and_folder_rescans_wait_for_their_delay()
    {
        Scans.RequestFolderRescan(1, "/x/a", TimeSpan.FromMinutes(2));
        Scans.RequestFolderRescan(1, "/x/a", TimeSpan.FromSeconds(1));
        Scans.Pending.Should().ContainSingle().Which.DueAt.Should().BeCloseTo(DateTime.UtcNow.AddSeconds(1), TimeSpan.FromSeconds(2));
        Scans.TakeDue(out var next).Should().BeNull();
        next.Should().NotBeNull();

        Scans.RequestScan(1);
        Scans.RequestScan(1, ignoreMissingGuard: true);
        Scans.Pending.Should().ContainSingle("a full scan absorbs pending folder rescans").Which.IgnoreMissingGuard.Should().BeTrue();
        Scans.TakeDue(out _)!.Folder.Should().BeNull();
        Scans.Pending.Should().BeEmpty();
    }

    [Fact]
    public async Task Reprobe_marks_one_file_due()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        var path = _h.Write("Gamma (2003)/Gamma (2003).mkv");
        await _h.ScanAndProbeAsync(library);
        (await Scans.RequestReprobeAsync(path)).Should().BeTrue();
        (await _h.FileAsync("Gamma (2003)/Gamma (2003).mkv")).NextProbeAt.Should().NotBeNull();
        (await Scans.RequestReprobeAsync(123_456)).Should().BeFalse();
        await _h.Probes.ProbeDueAsync(library, CancellationToken.None);
        _h.Probe.Calls.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_new_episode_next_to_a_tmdb_bound_sibling_joins_that_show_without_a_local_root()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Example Series/Season 1/Example Series - S01E01.mkv");
        await _h.ScanAsync(library);
        var show = (await _h.ItemsAsync(CatalogItemType.Show)).Single();
        // The matcher matched the show: it now carries a TMDB id and key.
        await using (var db = _h.Db())
            await db.CatalogItems.Where(i => i.Id == show.Id).ExecuteUpdateAsync(u => u
                .SetProperty(i => i.IdentityKey, IdentityKeys.ShowTmdb(4242))
                .SetProperty(i => i.TmdbId, 4242));

        _h.Write("Example Series/Season 2/Example Series - S02E01.mkv");
        await _h.ScanAsync(library);

        var shows = await _h.ItemsAsync(CatalogItemType.Show);
        shows.Should().ContainSingle("the bound sibling hint resolves the TMDB key before a local root is created");
        (await _h.ItemsAsync(CatalogItemType.Episode)).Should().OnlyContain(e => e.GrandparentId == show.Id);

        var lookup = _h.Services.GetRequiredService<IBoundSiblingLookup>();
        var sibling = await lookup.FindAsync(new BoundSiblingQuery(library, Snacks.MediaServer.Library.Classification.VideoItemKind.Episode,
            _h.PathOf("Example Series"), _h.PathOf("Example Series/Season 3"), "show:local:x", null), CancellationToken.None);
        sibling.Should().NotBeNull();
        sibling!.TmdbId.Should().Be(4242);
    }

    [Fact]
    public async Task A_tmdb_tag_in_the_folder_name_creates_the_tmdb_keyed_root_directly()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        _h.Write("Tagged Film (2009) {tmdb-603}/Tagged Film (2009) {tmdb-603}.mkv");
        await _h.ScanAsync(library);
        var movie = (await _h.ItemsAsync(CatalogItemType.Movie)).Single();
        (movie.IdentityKey, movie.TmdbId, movie.MatchState).Should().Be((IdentityKeys.MovieTmdb(603), 603, MatchState.Unmatched));
    }
}
