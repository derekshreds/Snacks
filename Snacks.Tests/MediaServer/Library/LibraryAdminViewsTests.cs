using FluentAssertions;
using Snacks.MediaServer.Admin;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library;
using Snacks.MediaServer.Library.Scanning;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary>
///     Pure mapping rules of the admin library views: which warnings are shown (persisted full-scan warnings
///     vs. the live status), the missing-guard flag, kind parsing, UTC marking and folder-overlap warnings.
/// </summary>
public sealed class LibraryAdminViewsTests
{
    private const string Guard = "3 of 5 available files (60 %) would be marked missing, more than the 20 % missing-file guard allows; nothing was changed.";
    private const string Unreadable = "'/media/a' could not be read (denied); files under it were not marked missing.";

    [Fact]
    public void Persisted_warnings_show_until_a_scan_runs_in_this_process()
    {
        var status = new LibraryStatus { LibraryId = 1 };
        LibraryAdminViews.Warnings(Guard + LibraryScanner.WarningSeparator + Unreadable, status).Should().Equal(Guard, Unreadable);
        LibraryAdminViews.Warnings(null, status).Should().BeEmpty();
    }

    [Fact]
    public void A_live_full_scan_replaces_the_persisted_warnings_and_a_targeted_rescan_adds_its_own()
    {
        var full = new LibraryStatus { LibraryId = 1, CompletedAt = DateTime.UtcNow, Warnings = [] };
        LibraryAdminViews.Warnings(Guard, full).Should().BeEmpty("the full scan that just ran had no warnings");

        var targeted = new LibraryStatus { LibraryId = 1, CompletedAt = DateTime.UtcNow, Folder = "/media/a", Warnings = [Unreadable] };
        LibraryAdminViews.Warnings(Guard, targeted).Should().Equal(Guard, Unreadable);
        LibraryAdminViews.Warnings(Unreadable, targeted).Should().Equal(Unreadable);
    }

    [Fact]
    public void The_missing_guard_flag_follows_the_guard_warning()
    {
        LibraryAdminViews.IsMissingGuard([Unreadable]).Should().BeFalse();
        LibraryAdminViews.IsMissingGuard([Unreadable, Guard]).Should().BeTrue();
        Guard.Should().Contain(LibraryScanner.MissingGuardMarker);
    }

    [Theory]
    [InlineData("video", true, LibraryKind.Video)]
    [InlineData(" Music ", true, LibraryKind.Music)]
    [InlineData("0", false, default(LibraryKind))]
    [InlineData("photos", false, default(LibraryKind))]
    [InlineData(null, false, default(LibraryKind))]
    public void Kind_parses_only_the_two_names(string? value, bool ok, LibraryKind expected)
    {
        LibraryAdminViews.TryParseKind(value, out var kind).Should().Be(ok);
        if (ok) kind.Should().Be(expected);
    }

    [Fact]
    public void Database_times_are_marked_utc()
    {
        var stored = new DateTime(2026, 10, 28, 12, 0, 0, DateTimeKind.Unspecified);
        LibraryAdminViews.Utc(stored)!.Value.Kind.Should().Be(DateTimeKind.Utc);
        LibraryAdminViews.Utc(stored)!.Value.Ticks.Should().Be(stored.Ticks);
        LibraryAdminViews.Utc(null).Should().BeNull();
    }

    [Fact]
    public void Overlap_warnings_name_the_other_library_for_nested_and_equal_folders()
    {
        var others = new[] { ("Everything", (IReadOnlyList<string>)["/media"]), ("Elsewhere", (IReadOnlyList<string>)["/other"]) };
        MediaLibraryService.OverlapWarnings(others, ["/media/shows"]).Should().ContainSingle().Which.Should().Contain("Everything");
        MediaLibraryService.OverlapWarnings(others, ["/media"]).Should().ContainSingle();
        MediaLibraryService.OverlapWarnings(others, ["/mediafiles"]).Should().BeEmpty("segment-aware, not a string prefix");
    }
}
