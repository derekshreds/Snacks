using FluentAssertions;
using Snacks.Services;
using Snacks.Tests.Fixtures;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     A worker advertises the free space of the filesystem that holds its job scratch directory —
///     the mount whose root is the longest path-prefix of that directory — not the free space of
///     <c>/</c>. In Docker, <c>/</c> is the small overlay while <c>/app/work</c> and <c>/tmp</c> are
///     bind mounts on a large disk; the master's slot check compares that number with 2.5x the source size.
/// </summary>
public sealed class WorkerDiskSpaceTests
{
    private const long GB = 1024L * 1024 * 1024;

    private static DiskSpace.Mount Mount(string root, long bytes) => new(root, () => bytes);

    /// <summary> The Docker host-networking layout: overlay root, bind-mounted work and temp. </summary>
    private static IEnumerable<DiskSpace.Mount> DockerMounts() =>
    [
        Mount("/", 15 * GB),
        Mount("/proc", 0),
        Mount("/app/work", 792 * GB),
        Mount("/tmp", 500 * GB),
        Mount("/etc/hosts", 15 * GB),     // single-file bind mount
    ];

    [Theory]
    [InlineData("/app/work")]
    [InlineData("/app/work/")]
    [InlineData("/app/work/remote-jobs")]
    [InlineData("/app/work/sub/deeper")]
    [InlineData("/app//work/sub")]
    public void Directory_on_a_bind_mount_reports_that_mount(string directory)
        => DiskSpace.AvailableBytes(directory, DockerMounts).Should().Be(792 * GB);

    [Fact]
    public void Separately_mounted_tmp_reports_its_own_space()
        => DiskSpace.AvailableBytes("/tmp/snacks", DockerMounts).Should().Be(500 * GB);

    [Fact]
    public void Directory_outside_every_bind_mount_reports_the_root()
        => DiskSpace.AvailableBytes("/app/config", DockerMounts).Should().Be(15 * GB);

    [Fact]
    public void A_mount_prefix_only_matches_on_whole_path_segments()
    {
        IEnumerable<DiskSpace.Mount> mounts() => [Mount("/", 15 * GB), Mount("/app/w", 1 * GB), Mount("/app/work", 792 * GB)];

        DiskSpace.AvailableBytes("/app/work/remote-jobs", mounts).Should().Be(792 * GB);
        DiskSpace.AvailableBytes("/app/workshop", mounts).Should().Be(15 * GB);
        DiskSpace.AvailableBytes("/app/w/x", mounts).Should().Be(1 * GB);
    }

    [Fact]
    public void A_later_mount_at_the_same_point_shadows_the_earlier_one()
    {
        IEnumerable<DiskSpace.Mount> mounts() => [Mount("/", 15 * GB), Mount("/app/work", 3 * GB), Mount("/app/work/", 792 * GB)];

        DiskSpace.AvailableBytes("/app/work", mounts).Should().Be(792 * GB);
    }

    [Fact]
    public void Odd_and_unreadable_entries_are_skipped()
    {
        IEnumerable<DiskSpace.Mount> mounts() =>
        [
            Mount("/", 15 * GB),
            Mount("none", 1),
            Mount("", 2),
            new DiskSpace.Mount(null!, () => 3),
            Mount("relative/path", 4),
            Mount("/app/work", 792 * GB),
        ];

        DiskSpace.AvailableBytes("/app/work/x", mounts).Should().Be(792 * GB);
    }

    [Fact]
    public void An_unreadable_matching_mount_falls_back_to_asking_the_path()
    {
        IEnumerable<DiskSpace.Mount> mounts() =>
            [Mount("/", 15 * GB), new DiskSpace.Mount("/app/work", () => throw new UnauthorizedAccessException())];

        DiskSpace.AvailableBytes("/app/work/x", mounts, path => path == "/app/work/x" ? 790 * GB : -1).Should().Be(790 * GB);
        DiskSpace.AvailableBytes("/app/work/x", mounts).Should().Be(0);
    }

    [Fact]
    public void An_unreadable_mount_table_falls_back_to_asking_the_path()
    {
        IEnumerable<DiskSpace.Mount> mounts() => throw new IOException("mountinfo unreadable");

        DiskSpace.AvailableBytes("/app/work", mounts, _ => 792 * GB).Should().Be(792 * GB);
        DiskSpace.AvailableBytes("/app/work", mounts, _ => throw new IOException()).Should().Be(0);
    }

    /// <summary>
    ///     On a real Linux host the lookup agrees with statvfs on the directory itself (what
    ///     <see cref="DriveInfo"/> reports when handed the path rather than its root).
    /// </summary>
    [LinuxOnlyFact]
    public void On_linux_the_answer_matches_statvfs_of_the_directory()
    {
        var dir = Directory.CreateTempSubdirectory("snacks-disk-").FullName;
        try
        {
            long expected = new DriveInfo(dir).AvailableFreeSpace;
            long actual   = DiskSpace.AvailableBytes(dir);
            // Free space moves while the test runs; allow a little drift.
            actual.Should().BeCloseTo(expected, (ulong)(64L * 1024 * 1024));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
