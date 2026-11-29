using System.Security.Cryptography;
using FluentAssertions;
using Serilog.Core;
using Serilog.Events;
using SkiaSharp;
using Snacks.MediaServer.Catalog.Artwork;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     What the artwork store logs about originals it cannot decode or read: one "could not be decoded" Warning per original, the worker's
///     repeats of the same original at Debug, one give-up Warning, and nothing for a request after it; one Warning per unreadable original;
///     and both memos (undecodable and unreadable originals) hold exactly 4,096 originals and forget the OLDEST at the cap, never all of
///     them. Serilog's global logger is replaced while it runs, so the class runs in <see cref="GlobalLogSinkCollection"/> (alone: a class
///     of a parallel collection would log into the sink or replace it); its own image (its own key) filters the lines, and a failure
///     prints the events it judged. Synthetic images.
/// </summary>
[Collection(GlobalLogSinkCollection.Name)]
public sealed class ArtworkStoreLoggingTests
{

    private static readonly byte[] Corrupt = [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07];

    /// <summary>
    ///     <paramref name="n"/> originals of their own keys, each a copy of one ingested 1000 × 1500 original's info (the key rewritten) with
    ///     <paramref name="body"/> on disk (null: the ingested original's own bytes).
    /// </summary>
    private static async Task<List<string>> OriginalsAsync(ArtworkStoreHarness harness, ArtworkStore store, int n, byte[]? body)
    {
        var image = TestImages.Split(1000, 1500, SKColors.Teal, SKColors.Black, 0.3);
        var template = (await store.IngestFromBytesAsync(image, CancellationToken.None)).Key;
        var info = File.ReadAllText(ArtworkStore.InfoPath(harness.Root, template));
        var bytes = body ?? File.ReadAllBytes(harness.OriginalPath(template));
        var keys = new List<string>(n);
        for (var i = 0; i < n; i++)
        {
            var key = Convert.ToHexString(SHA256.HashData(BitConverter.GetBytes(i))).ToLowerInvariant();
            var original = ArtworkStore.OriginalPath(harness.Root, key);
            Directory.CreateDirectory(Path.GetDirectoryName(original)!);
            File.WriteAllBytes(original, bytes);
            File.WriteAllText(ArtworkStore.InfoPath(harness.Root, key), info.Replace(template, key, StringComparison.Ordinal));
            keys.Add(key);
        }
        return keys;
    }

    /// <summary> The Warnings naming <paramref name="key"/> with <paramref name="text"/>, shown (level, SourceContext, text): a failing count prints them. </summary>
    private static List<string> Warnings(CapturingSerilogSink sink, string key, string text)
        => sink.Events.Where(e => e.Level == LogEventLevel.Warning && e.Text.Contains(key, StringComparison.Ordinal) && e.Text.Contains(text, StringComparison.Ordinal))
               .Select(CapturingSerilogSink.Show).ToList();

    [Fact]
    public async Task An_undecodable_original_is_warned_once_its_repeats_go_to_Debug_with_one_give_up_and_a_later_request_logs_nothing()
    {
        using var serilog = CapturingSerilogSink.Install(out var sink);
        var (harness, time) = PrerenderClock.OneWidth();
        using var cleanup = harness;
        var store = harness.NewStore();
        store.PrerenderFault = (k, _) => File.WriteAllBytes(harness.OriginalPath(k), [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07]);   // the only key
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.DarkOrchid, SKColors.Black, 0.3), CancellationToken.None)).Key;
        await PrerenderClock.StepUntilAsync(time, store, () => store.KeyGivenUp(key), 0.25, 40);
        store.KeyGivenUp(key).Should().BeTrue("three rejected decodes in a row");
        store.RendersStarted.Should().Be(3);
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        store.RendersStarted.Should().Be(3, "a request after the give-up answers at once");

        // The same predicates over the same text (Lines and Events hold one text per event); each
        // assertion is over the shown events (level, SourceContext, text), so a failure prints the events it judged.
        var mine = sink.Events.Where(e => e.Text.Contains(key, StringComparison.Ordinal)).ToList();
        mine.Where(e => e.Text.Contains("could not be decoded for a variant", StringComparison.Ordinal)).Select(CapturingSerilogSink.Show)
            .Should().HaveCount(1, "one Warning per original");
        mine.Where(e => e.Text.Contains("still cannot be decoded for a variant", StringComparison.Ordinal)).Select(CapturingSerilogSink.Show)
            .Should().HaveCount(2, "the worker's repeats of the same original: Debug");
        mine.Where(e => e.Text.Contains("times; it is skipped", StringComparison.Ordinal)).Select(CapturingSerilogSink.Show)
            .Should().HaveCount(1, "one give-up Warning");
        // Pinned by LEVEL, not by text alone — the first line names the original at Warning, the worker's repeats are Debug, the give-up
        // is a Warning (the sink keeps each event's level).
        var levels = mine;
        levels.Where(e => e.Text.Contains("could not be decoded for a variant", StringComparison.Ordinal)).Should().ContainSingle()
            .Which.Level.Should().Be(LogEventLevel.Warning, "the first rejected decode of an original is a Warning");
        var repeats = levels.Where(e => e.Text.Contains("still cannot be decoded for a variant", StringComparison.Ordinal)).ToList();
        repeats.Select(e => e.Level).Should().Equal([LogEventLevel.Debug, LogEventLevel.Debug], "its repeats are Debug; events: {0}",
                                                    string.Join(" | ", repeats.Select(CapturingSerilogSink.Show)));
        levels.Where(e => e.Text.Contains("times; it is skipped", StringComparison.Ordinal)).Should().ContainSingle()
            .Which.Level.Should().Be(LogEventLevel.Warning, "the give-up is a Warning");
    }

    [Fact]
    public async Task An_unreadable_original_is_warned_once_its_repeats_go_to_Debug_and_a_read_that_succeeds_forgets_it()
    {
        // The Warning naming the key is rate-limited as the "could not be decoded" one (once per original), but
        // nothing remembers the original as no image: a read that succeeds forgets it, so a later failure warns again. Levels are checked too.
        using var serilog = LevelMessageSink.Install(out var sink);
        using var harness = new ArtworkStoreHarness();                   // no pre-render widths: the requests alone
        var store = harness.NewStore();
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Coral, SKColors.MidnightBlue, 0.35), CancellationToken.None)).Key;
        List<string> Warnings() => sink.Lines.Where(l => l.Level == LogEventLevel.Warning && l.Text.Contains(key, StringComparison.Ordinal) && l.Text.Contains("could not be read", StringComparison.Ordinal)).Select(CapturingSerilogSink.Show).ToList();
        List<string> Repeats() => sink.Lines.Where(l => l.Level == LogEventLevel.Debug && l.Text.Contains(key, StringComparison.Ordinal) && l.Text.Contains("still cannot be read", StringComparison.Ordinal)).Select(CapturingSerilogSink.Show).ToList();
        List<string> Mentions() => sink.Lines.Where(l => l.Text.Contains(key, StringComparison.Ordinal) && l.Text.Contains("be read", StringComparison.Ordinal)).Select(CapturingSerilogSink.Show).ToList();
        using (UnreadableOriginal.Hold(harness.OriginalPath(key)))
            foreach (var width in new int?[] { 500, 500, null })
                (await store.OpenVariantAsync(key, width, CancellationToken.None)).Should().BeNull();
        Warnings().Should().HaveCount(1, "one Warning per original, naming its key");
        Repeats().Should().HaveCount(2, "the repeats of the same original: Debug");
        Mentions().Should().HaveCount(3, "nothing else about it");

        var answer = await store.OpenVariantAsync(key, 500, CancellationToken.None);
        answer.Should().NotBeNull("readable again: served at once");
        await answer!.Stream.DisposeAsync();
        using (UnreadableOriginal.Hold(harness.OriginalPath(key)))
            (await store.OpenVariantAsync(key, 780, CancellationToken.None)).Should().BeNull();
        Warnings().Should().HaveCount(2, "the read that succeeded forgot it: a new failure warns again");
        Repeats().Should().HaveCount(2);

        // An original narrower than 32 px is served as is (its own open, not a render): an open that succeeds forgets it as well.
        var tiny = (await store.IngestFromBytesAsync(TestImages.Solid(20, 30, SKColors.Coral, SKEncodedImageFormat.Png), CancellationToken.None)).Key;
        List<string> TinyWarnings() => sink.Lines.Where(l => l.Level == LogEventLevel.Warning && l.Text.Contains(tiny, StringComparison.Ordinal) && l.Text.Contains("could not be read", StringComparison.Ordinal)).Select(CapturingSerilogSink.Show).ToList();
        using (UnreadableOriginal.Hold(harness.OriginalPath(tiny)))
            for (var i = 0; i < 2; i++) (await store.OpenVariantAsync(tiny, 500, CancellationToken.None)).Should().BeNull();
        TinyWarnings().Should().HaveCount(1);
        var small = await store.OpenVariantAsync(tiny, 500, CancellationToken.None);
        small.Should().NotBeNull("readable again: served as is");
        await small!.Stream.DisposeAsync();
        using (UnreadableOriginal.Hold(harness.OriginalPath(tiny)))
            (await store.OpenVariantAsync(tiny, 500, CancellationToken.None)).Should().BeNull();
        TinyWarnings().Should().HaveCount(2, "an open of the original that succeeded forgot it as well");
        Warnings().Should().HaveCount(2);
        Repeats().Should().HaveCount(2);
    }

    [Fact]
    public async Task A_changed_original_that_still_cannot_be_read_is_warned_again()
    {
        // Rate-limited per original as the "could not be decoded" Warning: by its signature (info and length), not by its key alone.
        using var serilog = LevelMessageSink.Install(out var sink);
        using var harness = new ArtworkStoreHarness();                   // no pre-render widths: the requests alone
        var store = harness.NewStore();
        var image = TestImages.Split(1000, 1500, SKColors.Coral, SKColors.MidnightBlue, 0.65);
        var key = (await store.IngestFromBytesAsync(image, CancellationToken.None)).Key;
        List<string> Warnings() => sink.Lines.Where(l => l.Level == LogEventLevel.Warning && l.Text.Contains(key, StringComparison.Ordinal) && l.Text.Contains("could not be read", StringComparison.Ordinal)).Select(CapturingSerilogSink.Show).ToList();
        using (UnreadableOriginal.Hold(harness.OriginalPath(key)))
        {
            (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
            (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        }
        Warnings().Should().HaveCount(1);
        File.WriteAllBytes(harness.OriginalPath(key), [.. image, 0x00, 0x00]);   // rewritten at another length, never read in between
        using (UnreadableOriginal.Hold(harness.OriginalPath(key)))
            (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        Warnings().Should().HaveCount(2, "another original (its length changed) that cannot be read is warned once more");
    }

    [Fact]
    public async Task Ten_undecodable_originals_asked_in_turn_are_each_decoded_and_warned_once()
    {
        // Asked in turn (all ten, three times over), so a memo smaller than ten would forget each one before it is asked again.
        using var serilog = CapturingSerilogSink.Install(out var sink);
        using var harness = new ArtworkStoreHarness();
        var store = harness.NewStore();
        var keys = await OriginalsAsync(harness, store, 10, Corrupt);
        for (var round = 0; round < 3; round++)
            foreach (var key in keys)
                (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        store.RendersStarted.Should().Be(10, "each original is decoded once; its later asks answer at once");
        foreach (var key in keys) Warnings(sink, key, "could not be decoded for a variant").Should().HaveCount(1, "one Warning per original");
    }

    [Fact]
    public async Task The_undecodable_memo_holds_exactly_4096_originals_and_forgets_the_oldest_first()
    {
        // 4,097 distinct rejected originals: the memo keeps the newest 4,096. Clearing ALL of them at the 4,097th would decode and warn every
        // recent one again at its next ask (a store with more bad originals than the cap would re-warn them in bursts).
        using var serilog = CapturingSerilogSink.Install(out var sink);
        using var harness = new ArtworkStoreHarness();
        var store = harness.NewStore();
        var keys = await OriginalsAsync(harness, store, 4097, Corrupt);
        foreach (var key in keys) (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        store.RendersStarted.Should().Be(4097);
        store.RejectedCount.Should().Be(4096, "the cap is 4,096 exactly");
        store.KeyRejected(keys[0]).Should().BeFalse("the OLDEST original is the one forgotten");
        store.KeyRejected(keys[1]).Should().BeTrue("the next-oldest is kept");

        foreach (var recent in new[] { keys[4095], keys[4096] })
            (await store.OpenVariantAsync(recent, 500, CancellationToken.None)).Should().BeNull();
        store.RendersStarted.Should().Be(4097, "recent originals are answered at once — not decoded again");
        Warnings(sink, keys[4095], "could not be decoded for a variant").Should().HaveCount(1, "and not warned again");
        Warnings(sink, keys[4096], "could not be decoded for a variant").Should().HaveCount(1);
    }

    [Fact]
    public async Task The_unreadable_memo_holds_exactly_4096_originals_and_forgets_the_oldest_first()
    {
        // Each original is held locked (FileShare.None: an exclusive flock on Unix, which the store's shared open cannot get, also as root)
        // while it is asked: "could not be read", Warning once per original, remembered only for that Warning. 4,097 of them: the memo keeps the
        // newest 4,096 — a recent one unreadable again logs at Debug, not a second Warning; the memo is never cleared all at once.
        using var serilog = CapturingSerilogSink.Install(out var sink);
        using var harness = new ArtworkStoreHarness();
        var store = harness.NewStore();
        var keys = await OriginalsAsync(harness, store, 4097, body: null);
        async Task AskHeldAsync(string key)
        {
            using var hold = new FileStream(harness.OriginalPath(key), FileMode.Open, FileAccess.Read, FileShare.None);
            (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull("an original that cannot be read: no image for this ask");
        }
        foreach (var key in keys) await AskHeldAsync(key);
        store.UnreadableCount.Should().Be(4096, "the cap is 4,096 exactly");
        harness.Variants().Should().BeEmpty("no original could be read");

        await AskHeldAsync(keys[4096]);
        await AskHeldAsync(keys[4095]);
        Warnings(sink, keys[4096], "could not be read").Should().HaveCount(1, "a recent original unreadable again is not warned twice");
        Warnings(sink, keys[4095], "could not be read").Should().HaveCount(1);
        await AskHeldAsync(keys[0]);
        Warnings(sink, keys[0], "could not be read").Should().HaveCount(2, "the OLDEST was forgotten at the cap: warned again");
    }

    [Fact]
    public async Task An_undecodable_original_whose_write_time_alone_moved_is_still_no_image_without_a_decode()
    {
        // The content-identity guard, for the request memo: this store moves an original's write time itself on every ingest of the same
        // bytes, so a moved time alone is not a change — the content (read once then) settles it: still no image, no decode, no new Warning.
        using var serilog = CapturingSerilogSink.Install(out var sink);
        using var harness = new ArtworkStoreHarness();                   // no pre-render widths: the requests alone
        var store = harness.NewStore();
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Maroon, SKColors.Black, 0.3), CancellationToken.None)).Key;
        var original = harness.OriginalPath(key);
        File.WriteAllBytes(original, new byte[new FileInfo(original).Length]);   // garbled in place, the same length
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull("its decode is rejected");
        store.RendersStarted.Should().Be(1);
        store.KeyRejected(key).Should().BeTrue();

        File.SetLastWriteTimeUtc(original, File.GetLastWriteTimeUtc(original).AddMinutes(5));   // the same bytes, a later write time
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull("the same content: still no image");
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        store.RendersStarted.Should().Be(1, "not decoded again");
        Warnings(sink, key, "could not be decoded for a variant").Should().HaveCount(1, "and not warned again");
        store.KeyRejected(key).Should().BeTrue();
    }

    [Fact]
    public async Task An_unchanged_undecodable_original_is_reread_once_at_the_bound_and_rearmed_without_a_decode()
    {
        // The other side of the bound: an original that did NOT change costs one read per bound when asked — still no image, no decode, no
        // new Warning — and that read re-arms the memo, so the asks after it read nothing until the next bound.
        using var serilog = CapturingSerilogSink.Install(out var sink);
        using var harness = new ArtworkStoreHarness();
        var store = harness.NewStore();
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Olive, SKColors.Black, 0.3), CancellationToken.None)).Key;
        var original = harness.OriginalPath(key);
        File.WriteAllBytes(original, new byte[new FileInfo(original).Length]);
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull("its decode is rejected");
        var reads = store.IdentityReads;

        harness.Time.Offset += ArtworkStore.NegativeMemoRecheck + TimeSpan.FromSeconds(1);
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull("the same content: still no image");
        store.IdentityReads.Should().Be(reads + 1, "one read at the bound");
        for (var i = 0; i < 3; i++)
            (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        harness.Time.Offset += ArtworkStore.NegativeMemoRecheck - TimeSpan.FromSeconds(2);
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
        store.IdentityReads.Should().Be(reads + 1, "re-armed by that read: nothing is read again before the next bound");
        store.RendersStarted.Should().Be(1, "never decoded again");
        Warnings(sink, key, "could not be decoded for a variant").Should().HaveCount(1, "and never warned again");
    }
}

/// <summary> A global Serilog sink that keeps each event's level and rendered message, without the exception text. </summary>
file sealed class LevelMessageSink : ILogEventSink
{
    /// <summary> Each event's level, rendered message and SourceContext (a failing assertion prints it). </summary>
    public System.Collections.Concurrent.ConcurrentQueue<(LogEventLevel Level, string Text, string? Source)> Lines { get; } = new();

    public void Emit(LogEvent logEvent) => Lines.Enqueue((logEvent.Level, logEvent.RenderMessage(), CapturingSerilogSink.SourceOf(logEvent)));

    public static IDisposable Install(out LevelMessageSink sink)
    {
        var previous = Serilog.Log.Logger;
        var capture = new LevelMessageSink();
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(capture).CreateLogger();
        sink = capture;
        return new Restore(previous);
    }

    private sealed class Restore(Serilog.ILogger previous) : IDisposable
    {
        public void Dispose() => Serilog.Log.Logger = previous;
    }
}
