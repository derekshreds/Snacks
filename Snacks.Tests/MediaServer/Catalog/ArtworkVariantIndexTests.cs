using System.Diagnostics;
using FluentAssertions;
using Snacks.MediaServer.Catalog.Artwork;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     The variant LRU index: forgetting one original's variants — what garbage collection
///     does for every deleted original — visits only that original's entries, so removing a library's worth of
///     originals stays linear, and the size and recency bookkeeping stay exact. Paths are synthetic; nothing is written.
/// </summary>
public sealed class ArtworkVariantIndexTests
{
    private static readonly int[] Widths = [185, 342, 500, 780];

    private static string Directory(int original) => Path.Combine("/artwork-index-test", "variants", "ab", "cd", original.ToString("D64"));

    [Fact]
    public void Forgetting_one_originals_variants_costs_only_that_originals_entries()
    {
        var index = new ArtworkVariantIndex();
        var now = DateTime.UtcNow;
        const int originals = 50_000;
        for (var i = 0; i < originals; i++)
            foreach (var width in Widths)
                index.Add(Path.Combine(Directory(i), width + ".webp"), 10, now);
        index.Count.Should().Be(originals * Widths.Length);

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20_000; i++) index.RemoveDirectory(Directory(i));
        watch.Stop();

        index.Count.Should().Be(30_000 * Widths.Length);
        index.Bytes.Should().Be(30_000L * Widths.Length * 10);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3), "20 000 removals over 200 000 entries must not scan the whole index each time");
    }

    [Fact]
    public void Removal_eviction_and_rerendering_keep_the_bookkeeping_exact()
    {
        var index = new ArtworkVariantIndex();
        var now = DateTime.UtcNow;
        foreach (var original in new[] { 1, 2, 3 })
            foreach (var width in Widths)
                index.Add(Path.Combine(Directory(original), width + ".webp"), 100, now);

        index.RemoveDirectory(Directory(2) + Path.DirectorySeparatorChar);
        index.Count.Should().Be(8);
        index.Bytes.Should().Be(800);
        index.RemoveDirectory(Directory(2));
        index.Count.Should().Be(8, "removing an unknown directory changes nothing");

        // Evicting down to one entry, then removing that entry's directory, leaves nothing behind.
        index.TakeVictims(budget: 0).Should().HaveCount(7);
        index.Count.Should().Be(1);
        index.RemoveDirectory(Directory(3));
        index.Count.Should().Be(0);
        index.Bytes.Should().Be(0);

        // A variant rendered again after its directory was forgotten is indexed (and forgettable) again.
        index.Add(Path.Combine(Directory(1), "185.webp"), 50, now);
        index.Bytes.Should().Be(50);
        index.RemoveDirectory(Directory(1));
        index.Bytes.Should().Be(0);
    }
}
