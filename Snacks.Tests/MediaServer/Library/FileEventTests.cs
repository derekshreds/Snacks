using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.Controllers;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.FileEvents;
using Snacks.MediaServer.Library.Scanning;
using Snacks.MediaServer.Playback.Extras;
using Snacks.Models;
using Snacks.Services;
using Snacks.Tests.Fixtures;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary> Records file events (and can throw, to prove the transcoder is insulated). </summary>
internal sealed class RecordingFileEvents : IMediaFileEvents
{
    public List<string> Events { get; } = new();

    public bool Throw { get; init; }

    public IDisposable? BeginFileWrite(params string[] paths) => Throw ? throw new InvalidOperationException("consumer failure") : null;

    public void FileReplaced(string oldPath, string newPath) => Add($"replaced|{oldPath}|{newPath}");

    public void ReplacementRenamed(string originalPath, string placedPath, string renamedPath)
        => Add($"renamed|{originalPath}|{placedPath}|{renamedPath}");

    public void OutputProduced(string sourcePath, string outputPath) => Add($"output|{sourcePath}|{outputPath}");

    public void FileDeleted(string path) => Add($"deleted|{path}");

    private void Add(string entry)
    {
        Events.Add(entry);
        if (Throw) throw new InvalidOperationException("consumer failure");
    }
}

/// <summary> The sink (bounded, drops while off, never throws) and the event handler. </summary>
[Collection("EnvConfigOverrides")]
public sealed class FileEventTests
{
    /******************************************************************
     *  Sink
     ******************************************************************/

    [Fact]
    public async Task The_sink_replaces_the_no_op_drops_while_disabled_and_never_throws()
    {
        using var context = new MediaServerTestContext();
        var sink = context.Services.GetRequiredService<IMediaFileEvents>();
        sink.Should().BeOfType<MediaFileEventSink>();
        var concrete = (MediaFileEventSink)sink;

        sink.FileReplaced("/a.mkv", "/a.mp4");
        sink.OutputProduced("/a.mkv", "/a [snacks].mkv");
        sink.FileDeleted("/a.mkv");
        concrete.DroppedWhileDisabled.Should().Be(3);
        concrete.Accepted.Should().Be(0);
        sink.BeginFileWrite("/a.mkv").Should().BeNull();
        context.AnyDatabaseFileExists().Should().BeFalse("events never touch the database while off");

        await context.SetEnabledAsync(true);
        sink.FileDeleted("/b.mkv");
        concrete.Accepted.Should().Be(1);

        // Full queue: extra events are dropped and counted, never awaited or thrown.
        for (var i = 0; i < MediaFileEventSink.Capacity + 10; i++) sink.FileDeleted($"/c{i}.mkv");
        concrete.DroppedFull.Should().BeGreaterThanOrEqualTo(10);
        sink.FileReplaced("/full.mkv", "/full.mp4");
        concrete.IsBusy("/full.mp4").Should().BeFalse("a dropped event must release its paths");
        var act = () => { sink.FileReplaced(null!, null!); sink.OutputProduced("", ""); sink.FileDeleted(null!); };
        act.Should().NotThrow();
        await context.SetEnabledAsync(false);
    }

    [Fact]
    public async Task Background_work_recognizes_active_local_and_remote_inputs_without_blocking_the_pending_queue()
    {
        using var queue = new InMemoryDb();
        using var context = new MediaServerTestContext(services => services.AddSingleton(sp =>
            new TranscodingService(sp.GetRequiredService<FileService>(), new FfprobeService(), new NullHubContext(), queue.CreateRepository(),
                                   mediaFileEvents: sp.GetRequiredService<IMediaFileEvents>())));
        await context.SetEnabledAsync(true);
        var sink = context.Services.GetRequiredService<MediaFileEventSink>();
        var encoder = context.Services.GetRequiredService<TranscodingService>();
        var item = new WorkItem { Path = Path.Combine(context.WorkDir, "Movie.mkv"), FileName = "Movie.mkv", Kind = MediaKind.Video };
        encoder.RequeueWorkItem(item, silent: true);
        sink.IsBusy(item.Path).Should().BeFalse();
        foreach (var status in new[] { WorkItemStatus.Uploading, WorkItemStatus.Processing, WorkItemStatus.Downloading })
        {
            item.Status = status;
            sink.IsBusy(item.Path).Should().BeTrue();
            sink.IsBusy(Path.Combine(context.WorkDir, "Another.mkv")).Should().BeFalse();
        }
        item.Status = WorkItemStatus.NoSavings;
        sink.IsBusy(item.Path).Should().BeFalse();
    }

    /******************************************************************
     *  Handler
     ******************************************************************/

    private static MediaFileEvent Event(MediaFileEventKind kind, string path, string? other = null) => new(kind, path, other, DateTime.UtcNow);

    [Fact]
    public async Task A_parked_source_a_long_running_staging_file_and_a_pending_swap_stay_out_of_scans()
    {
        using var context = new MediaServerTestContext();
        await context.SetEnabledAsync(true);
        var sink = context.Services.GetRequiredService<MediaFileEventSink>();
        using var h = new LibraryHarness(configure: s => s.AddSingleton(context.Services.GetRequiredService<MediaFileActivity>()));
        var library = await h.CreateLibraryAsync(LibraryKind.Video);
        var source = h.Write("One (2001).mkv");
        await h.ScanAsync(library);
        var before = await h.FileAsync("One (2001).mkv");
        var final = h.PathOf("One (2001).mp4");
        using (sink.BeginFileWrite(source, final, h.PathOf("One (2001) [snacks].mp4")))
        {
            File.Move(source, source + ".snacks.bak");
            h.Write("One (2001) [snacks].mp4", age: TimeSpan.FromHours(2));
            h.Write("Two (2002).mkv");
            var scan = await h.ScanAndProbeAsync(library, new LibraryScanOptions { IgnoreMissingGuard = true });
            (scan.Counts.FilesAdded, scan.Counts.FilesMissing, scan.Counts.FilesRebound).Should().Be((1, 0, 0));
            h.Probe.Calls.Should().Equal(h.PathOf("Two (2002).mkv"));
            (await h.FileAsync("One (2001).mkv")).ProbeAttempts.Should().Be(0);
            h.Move("One (2001) [snacks].mp4", "One (2001).mp4");
            sink.FileReplaced(source, final);
        }

        sink.IsBusy(final).Should().BeTrue("the library has not consumed the event yet");
        var pending = await h.ScanAsync(library, new LibraryScanOptions { IgnoreMissingGuard = true });
        (pending.Counts.FilesAdded, pending.Counts.FilesMissing, pending.Counts.FilesRebound).Should().Be((0, 0, 0));
        await h.Events.HandleAsync(await sink.Reader.ReadAsync(), CancellationToken.None);
        sink.IsBusy(source).Should().BeFalse();
        sink.IsBusy(final).Should().BeFalse();
        (await h.FileAsync("One (2001).mp4")).Id.Should().Be(before.Id);
    }

    [Fact]
    public async Task A_scan_that_walked_the_old_path_cannot_undo_an_event_committed_during_preparation()
    {
        using var h = new LibraryHarness();
        var library = await h.CreateLibraryAsync(LibraryKind.Video);
        var source = h.Write("One (2001).mkv");
        var unrelated = h.Write("Two (2002).mkv");
        await h.ScanAndProbeAsync(library);
        var before = await h.FileAsync("One (2001).mkv");
        File.Delete(unrelated);
        var other = h.Write("Two (2002).mp4"); // force a duration check before the write gate
        h.Probe.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = h.ScanAsync(library, new LibraryScanOptions { IgnoreMissingGuard = true });
        try
        {
            await Playback.EngineTestSupport.WaitUntilAsync(() => h.Probe.Calls.Contains(other), "scan enumerated the original file");
            var final = h.PathOf("One (2001).mp4");
            using var swap = h.Services.GetRequiredService<MediaFileActivity>().BeginWrite(source, final);
            File.Delete(source);
            h.Write("One (2001).mp4");
            await h.Events.HandleAsync(Event(MediaFileEventKind.Replaced, source, final), CancellationToken.None);
        }
        finally { h.Probe.Gate.SetResult(); }
        var result = await scan;
        result.Error.Should().BeNull();
        (result.Counts.FilesMissing, result.Counts.FilesAdded, result.Counts.FilesRebound).Should().Be((0, 0, 1));
        var after = await h.FileAsync("One (2001).mp4");
        (after.Id, after.MissingSince).Should().Be((before.Id, (DateTime?)null));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Only_a_finished_preview_of_the_verified_source_follows_a_same_path_replacement(bool sourceChanged, bool outputChanged)
    {
        using var h = new LibraryHarness();
        var library = await h.CreateLibraryAsync(LibraryKind.Video);
        var path = h.Write("Rho (2001).mkv");
        await h.ScanAndProbeAsync(library);
        var before = await h.FileAsync("Rho (2001).mkv");
        var item = (await h.ItemsOfFileAsync(before.Id)).Single();
        await using var db = h.Db();
        MediaAsset Asset(MediaAssetKind kind, MediaAssetState state, long delta = 0) => new()
        {
            Kind = kind, State = state, FileSize = before.Size + delta, FileMtime = before.Mtime, LibraryFileId = before.Id, CatalogItemId = item,
            ContentKey = TrickplayLayout.NewUrlKey(), UrlKey = state == MediaAssetState.Ready ? TrickplayLayout.NewUrlKey() : null,
            GeneratorVersion = PreviewPlan.GeneratorVersion, RequestedAt = DateTime.UtcNow,
        };
        var current = Asset(MediaAssetKind.Preview, MediaAssetState.Ready);
        db.MediaAssets.AddRange(current, Asset(MediaAssetKind.Preview, MediaAssetState.Ready, -1),
            Asset(MediaAssetKind.Preview, MediaAssetState.Queued), Asset(MediaAssetKind.Preview, MediaAssetState.Failed),
            Asset(MediaAssetKind.Trickplay, MediaAssetState.Ready), Asset(MediaAssetKind.ResumeFrame, MediaAssetState.Ready),
            Asset(MediaAssetKind.Markers, MediaAssetState.Ready));
        await db.SaveChangesAsync();
        if (sourceChanged) File.AppendAllText(path, " ");
        var input = LibraryEnumerator.Stat(path);
        h.Write("Rho (2001).mkv", new FakeMedia { Width = 960 }, TimeSpan.FromHours(2));
        var versions = new ReplacementVersions(input, LibraryEnumerator.Stat(path));
        if (outputChanged) File.AppendAllText(path, " ");
        await h.Events.HandleAsync(Event(MediaFileEventKind.Replaced, path, path) with { Versions = versions }, CancellationToken.None);
        var replaced = await h.FileAsync("Rho (2001).mkv");
        var updated = await db.MediaAssets.AsNoTracking().Where(a => a.FileMtime != before.Mtime).ToListAsync();
        if (sourceChanged || outputChanged)
        {
            updated.Should().BeEmpty("another application changed the input since the scan or the output before the event was handled");
            return;
        }
        var kept = updated.Should().ContainSingle().Which;
        (kept.Id, kept.FileSize, kept.FileMtime).Should().Be((current.Id, replaced.Size, replaced.Mtime));

        // A later, unrelated overwrite must invalidate even this carried preview.
        h.Write("Rho (2001).mkv", new FakeMedia { Duration = 45 }, TimeSpan.FromHours(3));
        await h.ScanAndProbeAsync(library);
        var external = await h.FileAsync("Rho (2001).mkv");
        (await db.MediaAssets.AsNoTracking().AnyAsync(a => a.FileMtime == external.Mtime)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_post_encode_rename_keeps_the_original_identity_even_when_it_beats_the_replacement_event(bool applyFirst)
    {
        using var h = new LibraryHarness();
        var library = await h.CreateLibraryAsync(LibraryKind.Video);
        var original = h.Write("Rho (2001).mp4");
        await h.ScanAndProbeAsync(library);
        var before = await h.FileAsync("Rho (2001).mp4");
        var item = (await h.ItemsOfFileAsync(before.Id)).Single();
        File.Delete(original);
        var placed = h.Write("Rho (2001).mkv", new FakeMedia { Width = 960 });
        var replacement = Event(MediaFileEventKind.Replaced, original, placed);
        if (applyFirst)
        {
            await h.Events.HandleAsync(replacement, CancellationToken.None);
            await h.Probes.ProbeDueAsync(null, CancellationToken.None);
        }
        var renamed = h.Move("Rho (2001).mkv", "Rho (2001) [AV1].mkv");
        if (!applyFirst) await h.Events.HandleAsync(replacement, CancellationToken.None);
        await h.Events.HandleAsync(Event(MediaFileEventKind.Replaced, placed, renamed) with { OriginalPath = original }, CancellationToken.None);
        var scan = await h.ScanAndProbeAsync(library);
        (scan.Counts.FilesAdded, scan.Counts.FilesMissing, scan.Counts.FilesRebound).Should().Be((0, 0, 0));
        var row = await h.FileAsync("Rho (2001) [AV1].mkv");
        (row.Id, row.AddedAt, row.Width).Should().Be((before.Id, before.AddedAt, (int?)960));
        (await h.ItemsOfFileAsync(row.Id)).Should().Equal(item);
        h.Probe.Calls.Should().HaveCount(2, "only the original and the new streams need probing");
    }

    [Fact]
    public async Task FileReplaced_rebinds_in_place_and_reprobes()
    {
        using var h = new LibraryHarness();
        var library = await h.CreateLibraryAsync(LibraryKind.Video);
        var source = h.Write("Rho (2001)/Rho (2001).mkv", new FakeMedia { Duration = 100 });
        await h.ScanAndProbeAsync(library);
        var before = await h.FileAsync("Rho (2001)/Rho (2001).mkv");
        var item = (await h.ItemsOfFileAsync(before.Id)).Single();
        var user = await h.AddUserAsync("viewer-r");
        await h.SetStateAsync(user, item, lastFileId: before.Id);

        // Same container: in-place re-probe.
        h.Write("Rho (2001)/Rho (2001).mkv", new FakeMedia { Duration = 101 });
        await h.Events.HandleAsync(Event(MediaFileEventKind.Replaced, source, source), CancellationToken.None);
        var same = await h.FileAsync("Rho (2001)/Rho (2001).mkv");
        same.Id.Should().Be(before.Id);
        same.NextProbeAt.Should().NotBeNull();

        // Container change: rebind in place to the new path (same id, links, state).
        File.Delete(source);
        var output = h.Write("Rho (2001)/Rho (2001).mp4", new FakeMedia { Duration = 101 });
        await h.Events.HandleAsync(Event(MediaFileEventKind.Replaced, source, output), CancellationToken.None);
        await h.Probes.ProbeDueAsync(null, CancellationToken.None);
        var after = await h.FileAsync("Rho (2001)/Rho (2001).mp4");
        after.Id.Should().Be(before.Id);
        after.DurationSeconds.Should().Be(101);
        (await h.ItemsOfFileAsync(after.Id)).Should().Equal(item);

        // The next scan sees nothing to do.
        var rescan = await h.ScanAsync(library);
        (rescan.Counts.FilesAdded, rescan.Counts.FilesMissing, rescan.Counts.FilesChanged).Should().Be((0, 0, 0));
        await using var db = h.Db();
        (await db.UserItemStates.SingleAsync()).LastFileId.Should().Be(before.Id);
    }

    [Fact]
    public async Task FileReplaced_after_a_scan_indexed_the_new_path_folds_it_into_the_original_row()
    {
        using var h = new LibraryHarness();
        var library = await h.CreateLibraryAsync(LibraryKind.Video);
        for (var i = 0; i < 9; i++) h.Write($"Other {i} (2000)/Other {i} (2000).mkv");
        var source = h.Write("Sigma (2002)/Sigma (2002).mkv", new FakeMedia { Duration = 100 });
        await h.ScanAndProbeAsync(library);
        var original = await h.FileAsync("Sigma (2002)/Sigma (2002).mkv");
        var item = (await h.ItemsOfFileAsync(original.Id)).Single();

        File.Delete(source);
        var output = h.Write("Sigma (2002)/Sigma (2002).mp4", new FakeMedia { Duration = 50 });   // too different for rule 2
        await h.ScanAndProbeAsync(library);
        var duplicate = await h.FileAsync("Sigma (2002)/Sigma (2002).mp4");
        duplicate.Id.Should().NotBe(original.Id);
        var user = await h.AddUserAsync("viewer-s");
        await h.SetStateAsync(user, item, lastFileId: duplicate.Id);

        await h.Events.HandleAsync(Event(MediaFileEventKind.Replaced, source, output), CancellationToken.None);

        var rebound = await h.FileAsync("Sigma (2002)/Sigma (2002).mp4");
        rebound.Id.Should().Be(original.Id);
        await using var db = h.Db();
        (await db.LibraryFiles.AnyAsync(f => f.Id == duplicate.Id)).Should().BeFalse();
        (await db.UserItemStates.SingleAsync()).LastFileId.Should().Be(original.Id);
        (await h.ItemsOfFileAsync(original.Id)).Should().Equal(item);
        (await h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task OutputProduced_links_the_output_as_a_version_inside_or_outside_the_library()
    {
        using var h = new LibraryHarness();
        var library = await h.CreateLibraryAsync(LibraryKind.Video, "movies");
        var source = h.Write("movies/Tau (2003)/Tau (2003).mkv");
        await h.ScanAndProbeAsync(library);
        var sourceRow = await h.FileAsync("movies/Tau (2003)/Tau (2003).mkv");
        var item = (await h.ItemsOfFileAsync(sourceRow.Id)).Single();

        // Beside the source.
        var beside = h.Write("movies/Tau (2003)/Tau (2003) [snacks].mkv", age: TimeSpan.FromSeconds(1));
        await h.Events.HandleAsync(Event(MediaFileEventKind.OutputProduced, source, beside), CancellationToken.None);
        var besideRow = await h.FileAsync("movies/Tau (2003)/Tau (2003) [snacks].mkv");
        besideRow.IsExternalOutput.Should().BeFalse();
        (await h.ItemsOfFileAsync(besideRow.Id)).Should().Equal(item);

        // In an output directory outside every library folder: inherits the source's membership.
        var elsewhere = h.Write("encodes/Tau (2003) [snacks].mp4", age: TimeSpan.FromSeconds(1));
        await h.Events.HandleAsync(Event(MediaFileEventKind.OutputProduced, source, elsewhere), CancellationToken.None);
        var external = await h.FileAsync("encodes/Tau (2003) [snacks].mp4");
        external.IsExternalOutput.Should().BeTrue();
        (await h.ItemsOfFileAsync(external.Id)).Should().Equal(item);

        // Scans keep it (stat, not enumeration) and only mark it missing when it is really gone.
        var rescan = await h.ScanAndProbeAsync(library);
        (rescan.Counts.FilesMissing, rescan.Counts.FilesAdded).Should().Be((0, 0));
        await using (var db = h.Db())
            (await db.LibraryFileMembers.AnyAsync(m => m.LibraryFileId == external.Id && m.LibraryId == library)).Should().BeTrue();
        File.Delete(elsewhere);
        await h.ScanAsync(library, new Snacks.MediaServer.Library.Scanning.LibraryScanOptions { IgnoreMissingGuard = true });
        (await h.FileAsync("encodes/Tau (2003) [snacks].mp4")).MissingSince.Should().NotBeNull();

        // A source in no library: nothing happens.
        var stray = h.Write("loose/Upsilon.mkv");
        var strayOut = h.Write("loose/Upsilon [snacks].mkv");
        await h.Events.HandleAsync(Event(MediaFileEventKind.OutputProduced, stray, strayOut), CancellationToken.None);
        await using var check = h.Db();
        (await check.LibraryFiles.AnyAsync(f => f.FileName == "Upsilon [snacks].mkv")).Should().BeFalse();
        (await h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_external_music_output_stays_a_version_of_its_source_track_and_is_never_reparsed()
    {
        using var h = new LibraryHarness();
        var library = await h.CreateLibraryAsync(LibraryKind.Music, "music");
        var tags = new MusicTrackTagsBuilder("Kept Song", 1, "Kept Band", "Kept Album");
        var source = h.Write("music/Kept Band/Kept Album/01 - Kept Song.flac", new FakeMedia { Tags = tags.Build() });
        await h.ScanAndProbeAsync(library);
        var track = (await h.ItemsAsync(CatalogItemType.Track)).Single();

        // A tag-stripped encode in an output directory outside the library: re-parsing it from its
        // folder would invent an album named after the output directory.
        var output = h.Write("encodes/01 - Kept Song [snacks].m4a", new FakeMedia { Tags = new Snacks.MediaServer.Library.Classification.MusicTrackTags() });
        await h.Events.HandleAsync(Event(MediaFileEventKind.OutputProduced, source, output), CancellationToken.None);
        await h.Probes.ProbeDueAsync(null, CancellationToken.None);

        var row = await h.FileAsync("encodes/01 - Kept Song [snacks].m4a");
        row.IsExternalOutput.Should().BeTrue();
        row.ProbedAt.Should().NotBeNull();
        (await h.ItemsOfFileAsync(row.Id)).Should().Equal(track.Id);
        (await h.ItemsAsync(CatalogItemType.Album)).Should().ContainSingle();
        (await h.ItemsAsync(CatalogItemType.Track)).Should().ContainSingle();
    }

    private sealed record MusicTrackTagsBuilder(string Title, int Number, string Artist, string Album)
    {
        public Snacks.MediaServer.Library.Classification.MusicTrackTags Build()
            => new() { Title = Title, Track = Number, Artists = [Artist], Album = Album };
    }

    [Fact]
    public async Task FileDeleted_marks_the_file_missing_only_when_it_is_gone()
    {
        using var h = new LibraryHarness();
        var library = await h.CreateLibraryAsync(LibraryKind.Video);
        var phi = h.Write("Phi (2004)/Phi (2004).mkv");
        var chi = h.Write("Chi (2005)/Chi (2005).mkv");
        await h.ScanAsync(library);

        await h.Events.HandleAsync(Event(MediaFileEventKind.Deleted, chi), CancellationToken.None);
        (await h.FileAsync("Chi (2005)/Chi (2005).mkv")).MissingSince.Should().BeNull("the file still exists");

        File.Delete(phi);
        await h.Events.HandleAsync(Event(MediaFileEventKind.Deleted, phi), CancellationToken.None);
        (await h.FileAsync("Phi (2004)/Phi (2004).mkv")).MissingSince.Should().NotBeNull();
        (await h.ItemsAsync(CatalogItemType.Movie)).Single(m => m.Title == "Phi").IsAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task Replaced_for_an_unindexed_path_asks_for_a_targeted_rescan()
    {
        using var h = new LibraryHarness();
        var library = await h.CreateLibraryAsync(LibraryKind.Video);
        var output = h.Write("Psi (2006)/Psi (2006).mp4");
        var rescans = await h.Events.HandleAsync(Event(MediaFileEventKind.Replaced, h.PathOf("Psi (2006)/Psi (2006).mkv"), output), CancellationToken.None);
        rescans.Should().ContainSingle().Which.Should().Be(new FolderRescanRequest(library, Path.GetDirectoryName(output)!));
    }
}

/// <summary>
///     The transcoder raises each event exactly once at the designed point, and a throwing consumer
///     never fails a transcode. Driven through <see cref="TranscodingService.HandleRemoteCompletion"/>, which
///     shares the placement code with local completions.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class TranscoderEventRaiseTests : IDisposable
{
    private readonly InMemoryDb _db = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"snacks-events-{Guid.NewGuid():N}");
    private readonly string _libraryDir;
    private readonly string _stagingDir;
    private readonly string? _priorWorkDir;

    public TranscoderEventRaiseTests()
    {
        _libraryDir = Path.Combine(_root, "work", "uploads", "Movies", "Some Film (2001)");
        _stagingDir = Path.Combine(_root, "encode");
        Directory.CreateDirectory(_libraryDir);
        Directory.CreateDirectory(_stagingDir);
        _priorWorkDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR");
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", Path.Combine(_root, "work"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", _priorWorkDir);
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private TranscodingService Service(IMediaFileEvents events) =>
        new(new FileService(), new FfprobeService(), new NullHubContext(), _db.CreateRepository(), mediaFileEvents: events);

    private (WorkItem Item, string Output) Stage(string sourceName, string outputExt, MediaKind kind, string? outputDir = null)
    {
        var sourcePath = Path.Combine(_libraryDir, sourceName);
        File.WriteAllBytes(sourcePath, new byte[4096]);
        var output = Path.Combine(outputDir ?? _stagingDir, Path.GetFileNameWithoutExtension(sourceName) + " [snacks]" + outputExt);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(output, "encoded");
        return (new WorkItem { FileName = sourceName, Path = sourcePath, Size = 4096, Kind = kind, Status = WorkItemStatus.Processing }, output);
    }

    [Fact]
    public async Task Replace_raises_FileReplaced_once_with_the_final_path()
    {
        var events = new RecordingFileEvents();
        var (item, output) = Stage("Some Film (2001).mkv", ".mp4", MediaKind.Video);
        await Service(events).HandleRemoteCompletion(item, output, new EncoderOptions { DeleteOriginalFile = true }.WithStandInOutput());

        var final = Path.Combine(_libraryDir, "Some Film (2001).mp4");
        File.Exists(final).Should().BeTrue();
        File.Exists(item.Path + ".snacks.bak").Should().BeFalse("the event comes after the .bak delete");
        events.Events.Should().Equal($"replaced|{item.Path}|{final}");
    }

    [Fact]
    public async Task A_failing_cleanup_after_the_swap_still_raises_FileReplaced_once()
    {
        // The encode is moved into place; then the cleanup ("Deleting original" step) throws.
        var events = new RecordingFileEvents();
        var (item, output) = Stage("Some Film (2001).mkv", ".mp4", MediaKind.Video);
        using var service = new TranscodingService(new FileService(), new FfprobeService(), new FailingLogHubContext("Deleting original"),
                                             _db.CreateRepository(), mediaFileEvents: events);
        try
        {
            await service.HandleRemoteCompletion(item, output, new EncoderOptions { DeleteOriginalFile = true }.WithStandInOutput());
        }
        catch (InvalidOperationException)
        {
            // The job is reported as failed; the file on disk was replaced all the same.
        }

        var final = Path.Combine(_libraryDir, "Some Film (2001).mp4");
        File.Exists(final).Should().BeTrue("the swap happened before the cleanup failed");
        events.Events.Should().Equal($"replaced|{item.Path}|{final}");
    }

    /// <summary> A hub whose log broadcast throws for one message (fault injection after the swap). </summary>
    private sealed class FailingLogHubContext(string failingPrefix) : Microsoft.AspNetCore.SignalR.IHubContext<Snacks.Hubs.TranscodingHub>
    {
        private readonly NullHubContext _inner = new();

        public Microsoft.AspNetCore.SignalR.IHubClients Clients => new FailingClients(_inner.Clients, failingPrefix);

        public Microsoft.AspNetCore.SignalR.IGroupManager Groups => _inner.Groups;

        private sealed class FailingClients(Microsoft.AspNetCore.SignalR.IHubClients inner, string prefix) : Microsoft.AspNetCore.SignalR.IHubClients
        {
            public Microsoft.AspNetCore.SignalR.IClientProxy All => new FailingProxy(prefix);
            public Microsoft.AspNetCore.SignalR.IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => inner.AllExcept(excludedConnectionIds);
            public Microsoft.AspNetCore.SignalR.IClientProxy Client(string connectionId) => inner.Client(connectionId);
            public Microsoft.AspNetCore.SignalR.IClientProxy Clients(IReadOnlyList<string> connectionIds) => inner.Clients(connectionIds);
            public Microsoft.AspNetCore.SignalR.IClientProxy Group(string groupName) => inner.Group(groupName);
            public Microsoft.AspNetCore.SignalR.IClientProxy Groups(IReadOnlyList<string> groupNames) => inner.Groups(groupNames);
            public Microsoft.AspNetCore.SignalR.IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => inner.GroupExcept(groupName, excludedConnectionIds);
            public Microsoft.AspNetCore.SignalR.IClientProxy User(string userId) => inner.User(userId);
            public Microsoft.AspNetCore.SignalR.IClientProxy Users(IReadOnlyList<string> userIds) => inner.Users(userIds);
        }

        private sealed class FailingProxy(string prefix) : Microsoft.AspNetCore.SignalR.IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
                => args.OfType<string>().Any(a => a.StartsWith(prefix, StringComparison.Ordinal))
                    ? throw new InvalidOperationException("Injected failure after the swap.")
                    : Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Same_container_replace_raises_FileReplaced_with_equal_paths()
    {
        var events = new RecordingFileEvents();
        var (item, output) = Stage("Some Film (2001).mkv", ".mkv", MediaKind.Video);
        await Service(events).HandleRemoteCompletion(item, output, new EncoderOptions { DeleteOriginalFile = true }.WithStandInOutput());
        events.Events.Should().Equal($"replaced|{item.Path}|{item.Path}");
    }

    [Fact]
    public async Task Keep_both_beside_the_source_raises_OutputProduced_once()
    {
        var events = new RecordingFileEvents();
        var (item, output) = Stage("Some Film (2001).mkv", ".mkv", MediaKind.Video, outputDir: _libraryDir);
        await Service(events).HandleRemoteCompletion(item, output, new EncoderOptions { DeleteOriginalFile = false }.WithStandInOutput());
        events.Events.Should().Equal($"output|{item.Path}|{output}");
    }

    [Fact]
    public async Task Keep_both_in_an_output_directory_raises_OutputProduced_with_the_moved_path()
    {
        var events = new RecordingFileEvents();
        var outputDir = Path.Combine(_root, "output");
        var (item, output) = Stage("Some Film (2001).mkv", ".mkv", MediaKind.Video);
        var options = new EncoderOptions { DeleteOriginalFile = false, OutputDirectory = outputDir, EncodeDirectory = _stagingDir };
        await Service(events).HandleRemoteCompletion(item, output, options.WithStandInOutput());
        var placed = Path.Combine(outputDir, Path.GetFileName(output));
        File.Exists(placed).Should().BeTrue();
        events.Events.Should().Equal($"output|{item.Path}|{placed}");
    }

    [Fact]
    public async Task Music_keep_both_and_replace_raise_their_events_once()
    {
        var keepEvents = new RecordingFileEvents();
        var (keepItem, keepOutput) = Stage("01 - Song.flac", ".m4a", MediaKind.Music);
        var keep = new EncoderOptions();
        keep.Music.DeleteOriginalFile = false;
        await Service(keepEvents).HandleRemoteCompletion(keepItem, keepOutput, keep.WithStandInOutput());
        keepEvents.Events.Should().Equal($"output|{keepItem.Path}|{Path.Combine(_libraryDir, "01 - Song [snacks].m4a")}");

        var replaceEvents = new RecordingFileEvents();
        var (replaceItem, replaceOutput) = Stage("02 - Song.flac", ".m4a", MediaKind.Music);
        var replace = new EncoderOptions();
        replace.Music.DeleteOriginalFile = true;
        await Service(replaceEvents).HandleRemoteCompletion(replaceItem, replaceOutput, replace.WithStandInOutput());
        replaceEvents.Events.Should().Equal($"replaced|{replaceItem.Path}|{Path.Combine(_libraryDir, "02 - Song.m4a")}");
    }

    [Fact]
    public async Task A_throwing_consumer_never_fails_the_transcode()
    {
        var events = new RecordingFileEvents { Throw = true };
        var (item, output) = Stage("Some Film (2001).mkv", ".mp4", MediaKind.Video);
        await Service(events).HandleRemoteCompletion(item, output, new EncoderOptions { DeleteOriginalFile = true }.WithStandInOutput());
        item.Status.Should().Be(WorkItemStatus.Completed);
        events.Events.Should().ContainSingle();
    }

    [Fact]
    public async Task No_savings_raises_nothing()
    {
        var events = new RecordingFileEvents();
        var (item, output) = Stage("Some Film (2001).mkv", ".mkv", MediaKind.Video);
        File.WriteAllBytes(output, new byte[8192]);   // bigger than the source
        await Service(events).HandleRemoteCompletion(item, output, new EncoderOptions { DeleteOriginalFile = true }.WithStandInOutput());
        item.Status.Should().Be(WorkItemStatus.NoSavings);
        events.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task Library_health_delete_raises_FileDeleted_after_the_file_is_gone()
    {
        var events = new RecordingFileEvents();
        var path = Path.Combine(_libraryDir, "Broken.mkv");
        File.WriteAllBytes(path, new byte[16]);

        // The controller's other dependencies are irrelevant to the private delete helper.
        var controller = (LibraryController)RuntimeHelpers.GetUninitializedObject(typeof(LibraryController));
        SetField(controller, "_fileService", new FileService());
        SetField(controller, "_mediaFileRepo", _db.CreateRepository());
        SetField(controller, "_mediaFileEvents", events);
        SetField(controller, "_playbackLeases", new NullPlaybackLeaseRegistry());
        var tryDelete = typeof(LibraryController).GetMethod("TryDeleteFlaggedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var deleted = await (Task<bool>)tryDelete.Invoke(controller, [path])!;

        deleted.Should().BeTrue();
        File.Exists(path).Should().BeFalse();
        events.Events.Should().Equal($"deleted|{path}");

        var outside = Path.Combine(_root, "elsewhere.mkv");
        File.WriteAllBytes(outside, new byte[16]);
        (await (Task<bool>)tryDelete.Invoke(controller, [outside])!).Should().BeFalse();
        events.Events.Should().HaveCount(1, "a refused delete raises nothing");
    }

    private static void SetField(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
}
