using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Serilog.Events;
using SkiaSharp;
using Snacks.MediaServer;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.Tests.MediaServer.Events;
using Snacks.Tests.MediaServer.Playback;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     An ingested artwork's Home widths are rendered in the background, so the first Home finds them
///     made; a width not made yet is answered at once with the nearest larger one already made (briefly cached) while it is rendered; nothing
///     is pre-rendered when the variants fill their budget's share, nor when no width is configured (a store's own default). A rejected
///     decode is the key's failure; a paused render gives its slot back for good and its deadline does not run while it pauses; a render
///     paused by a start becomes the floor's, counting the wait before it; a key's content is its info as well as its length. Synthetic images.
/// </summary>
public sealed class ArtworkPrerenderTests
{
    private static ArtworkStoreHarness Harness(long budget = 64 * 1024 * 1024)
    {
        var harness = new ArtworkStoreHarness(variantBudget: budget);
        harness.Options.PrerenderWidths = ArtworkStoreOptions.HomeWidths;
        return harness;
    }

    private static async Task SettledAsync(ArtworkStore store, int done)
        => await EngineTestSupport.WaitUntilAsync(() => store.PrerendersPending == 0 && store.PrerendersDone >= done, "the background renders finish", TimeSpan.FromSeconds(30));

    [Fact]
    public void The_modules_store_renders_homes_widths_ahead_and_a_bare_store_does_not()
    {
        ArtworkStoreOptions.HomeWidths.Should().Equal(342, 500, 780, 1920);
        new ArtworkStoreOptions().PrerenderWidths.Should().BeEmpty("a store built without the module's options renders on demand only");
    }

    [Fact]
    public async Task An_ingested_artwork_has_its_home_widths_made_before_anything_asks_and_the_first_home_renders_nothing()
    {
        using var harness = Harness();
        var key = (await harness.Store.IngestFromBytesAsync(TestImages.Split(2000, 3000, SKColors.Teal, SKColors.Black, 0.4), CancellationToken.None)).Key;
        await SettledAsync(harness.Store, 4);
        harness.Store.RendersStarted.Should().Be(4, "342, 500, 780 and 1920 px, each once");
        foreach (var width in ArtworkStoreOptions.HomeWidths)
        {
            var variant = (await harness.Store.OpenVariantAsync(key, width, CancellationToken.None))!;
            await variant.Stream.DisposeAsync();
            (variant.Width, variant.Substitute).Should().Be((width, false));
        }
        harness.Store.RendersStarted.Should().Be(4, "Home's requests found every width made: no render waited for");
    }

    [Fact]
    public async Task A_narrow_original_is_pre_rendered_only_up_to_its_own_width()
    {
        using var harness = Harness();
        await harness.Store.IngestFromBytesAsync(TestImages.Solid(421, 600, SKColors.Gray), CancellationToken.None);
        await SettledAsync(harness.Store, 2);
        harness.Store.RendersStarted.Should().Be(2, "342 px, and 421 px standing for 500, 780 and 1920 (never enlarged)");
    }

    [Fact]
    public async Task Background_renders_rest_between_them_so_the_worker_never_holds_a_whole_core()
    {
        // A scan's burst of new artwork used to be rendered back to back (one core until the queue was empty: ~550 renders in 52 s on a fresh
        // harness server, beside a starting playback). The worker now rests twice each render's own time (at least 50 ms) before the next.
        using var harness = Harness();
        var time = new ManualHoldTime();
        harness.Options.PrerenderTime = time;
        harness.Options.PrerenderPacing.Should().Be(2, "it rests twice each render's time: about a third of one core at most");
        await harness.Store.IngestFromBytesAsync(TestImages.Split(2000, 3000, SKColors.Teal, SKColors.Black, 0.4), CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => harness.Store.PrerendersDone == 1 && time.Armed == 1, "the first render is made and the worker rests", TimeSpan.FromSeconds(30));
        await Task.Delay(300);
        harness.Store.PrerendersDone.Should().Be(1, "the next render waits for the rest: this clock has not moved");
        for (var done = 2; done <= 4; done++)
        {
            time.Advance(ArtworkStoreOptions.PrerenderRestFloor.TotalSeconds);   // each render took 0 s on this clock: the 50 ms floor
            var expected = done;
            await EngineTestSupport.WaitUntilAsync(() => harness.Store.PrerendersDone == expected && time.Armed == 1, $"render {expected} after its rest", TimeSpan.FromSeconds(30));
        }
        harness.Store.PrerendersPending.Should().Be(0);
        harness.Store.RendersStarted.Should().Be(4);
    }

    /// <summary> Every render slot taken (a burst of renders, as a cold Home's cards make) while <paramref name="action"/> runs. </summary>
    private static async Task<T> BusyAsync<T>(ArtworkStore store, Func<Task<T>> action)
    {
        var slots = new List<SemaphoreSlim>();
        while (store.VariantSlots.Wait(0)) slots.Add(store.VariantSlots);
        try { return await action(); }
        finally { foreach (var slot in slots) slot.Release(); }
    }

    [Fact]
    public async Task While_every_render_slot_is_taken_a_width_not_made_yet_is_answered_at_once_with_the_nearest_larger_one_and_then_made_itself()
    {
        using var harness = Harness();
        harness.Options.PrerenderWidths = [500];                 // only 500 is made ahead here
        var key = (await harness.Store.IngestFromBytesAsync(TestImages.Split(2000, 1200, SKColors.Orange, SKColors.Black, 0.3), CancellationToken.None)).Key;
        await SettledAsync(harness.Store, 1);
        harness.Options.PrerenderWidths = ArtworkStoreOptions.HomeWidths;

        var first = (await BusyAsync(harness.Store, () => harness.Store.OpenVariantAsync(key, 342, CancellationToken.None)))!;
        await first.Stream.DisposeAsync();
        (first.Width, first.Substitute).Should().Be((500, true), "the nearest larger width already made, at once");
        first.ETag.Should().Contain("-500\"", "its own width's tag");
        await SettledAsync(harness.Store, 2);
        var exact = (await harness.Store.OpenVariantAsync(key, 342, CancellationToken.None))!;
        await exact.Stream.DisposeAsync();
        (exact.Width, exact.Substitute).Should().Be((342, false), "made in the background meanwhile");

        var none = (await BusyAsync(harness.Store, () => harness.Store.OpenVariantAsync(key, 185, CancellationToken.None)))!;   // 342 is within twice 185
        await none.Stream.DisposeAsync();
        (none.Width, none.Substitute).Should().Be((342, true));
        var free = (await harness.Store.OpenVariantAsync(key, 185, CancellationToken.None))!;   // a slot is free: rendered now, as before
        await free.Stream.DisposeAsync();
        (free.Width, free.Substitute).Should().Be((185, false));
        await SettledAsync(harness.Store, 3);
        var slots = new List<SemaphoreSlim>();
        while (harness.Store.VariantSlots.Wait(0)) slots.Add(harness.Store.VariantSlots);
        var far = harness.Store.OpenVariantAsync(key, 92, CancellationToken.None);   // nothing made within twice 92: it waits for a slot
        await Task.Delay(50);
        far.IsCompleted.Should().BeFalse("no larger width within twice 92 is made: it renders, waiting for a slot");
        foreach (var slot in slots) slot.Release();
        var farAnswer = (await far)!;
        await farAnswer.Stream.DisposeAsync();
        (farAnswer.Width, farAnswer.Substitute).Should().Be((92, false));
    }

    [Fact]
    public async Task Nothing_is_pre_rendered_once_the_variants_fill_their_budgets_share()
    {
        using var harness = Harness(budget: 1);
        var first = (await harness.Store.IngestFromBytesAsync(TestImages.Split(2000, 3000, SKColors.Teal, SKColors.Black, 0.4), CancellationToken.None)).Key;
        await SettledAsync(harness.Store, 4);                     // the first one's widths, queued before anything was measured
        (await harness.Store.OpenVariantAsync(first, 342, CancellationToken.None))!.Stream.Dispose();   // the index is loaded: over its 1-byte budget
        var renders = harness.Store.RendersStarted;
        var done = harness.Store.PrerendersDone;
        await harness.Store.IngestFromBytesAsync(TestImages.Split(1800, 2700, SKColors.Red, SKColors.Navy, 0.5), CancellationToken.None);
        harness.Store.PrerendersPending.Should().Be(0, "the variants fill their budget: nothing more is made ahead");
        harness.Store.PrerendersDone.Should().Be(done);
        harness.Store.RendersStarted.Should().Be(renders);
    }

    /******************************************************************
     *  Never smaller; yields to playback; survives a failure
     ******************************************************************/

    [Fact]
    public async Task The_fast_path_never_answers_with_a_smaller_width_than_asked()
    {
        // Only 342 is made; every render slot is taken; 500 is asked: nothing larger within twice 500 is made, so it waits for a slot and is
        // rendered — 342 would be blurry where 500 is shown.
        using var harness = Harness();
        harness.Options.PrerenderWidths = [342];
        var key = (await harness.Store.IngestFromBytesAsync(TestImages.Split(2000, 3000, SKColors.Teal, SKColors.Black, 0.4), CancellationToken.None)).Key;
        await SettledAsync(harness.Store, 1);
        harness.Options.PrerenderWidths = ArtworkStoreOptions.HomeWidths;
        var slots = new List<SemaphoreSlim>();
        while (harness.Store.VariantSlots.Wait(0)) slots.Add(harness.Store.VariantSlots);
        var asked = harness.Store.OpenVariantAsync(key, 500, CancellationToken.None);
        await Task.Delay(100);
        asked.IsCompleted.Should().BeFalse("the only width made (342) is smaller than asked: no substitute, it waits for a slot");
        foreach (var slot in slots) slot.Release();
        var answer = (await asked)!;
        await answer.Stream.DisposeAsync();
        (answer.Width, answer.Substitute).Should().Be((500, false));
    }

    /// <summary> Steps <paramref name="time"/> one second, marking playback active first when <paramref name="busy"/>, and waits until the worker is armed again. </summary>
    private static async Task StepAsync(ManualHoldTime time, ArtworkStore store, PlaybackActivity activity, bool busy)
    {
        if (busy) activity.Active();
        time.Advance(1);
        await EngineTestSupport.WaitUntilAsync(() => time.Armed == 1 || store.PrerendersPending == 0, "the worker waits again (a yield or a rest)", TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task The_pre_render_waits_while_playback_is_busy_renders_3_s_after_it_and_at_most_once_per_30_s_while_it_stays_busy()
    {
        // Background renders must not take CPU from starting playbacks (a fresh scan's backlog added 1.67 s to a stress start's first
        // picture). The worker waits while playback starts or decodes a lead, renders once it has been quiet 3 s, and while it stays busy
        // renders one width per 30 s (a library's backlog still finishes during continuous viewing). One clock for all of it.
        using var harness = Harness();
        var time = new ManualHoldTime();
        harness.Options.PrerenderTime = time;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        activity.Active();                                        // a playback start: busy until 3 s from now
        await store.IngestFromBytesAsync(TestImages.Split(2000, 3000, SKColors.Teal, SKColors.Black, 0.4), CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => time.Armed == 1 && store.PrerenderYields > 0, "the worker yields to playback", TimeSpan.FromSeconds(30));
        await Task.Delay(300);
        store.PrerendersDone.Should().Be(0, "playback is busy: nothing is rendered");
        await StepAsync(time, store, activity, busy: false);
        await StepAsync(time, store, activity, busy: false);
        store.PrerendersDone.Should().Be(0, "2 s after the last mark it still waits");
        await StepAsync(time, store, activity, busy: false);
        store.PrerendersDone.Should().Be(1, "3 s quiet: it renders");

        // Playback stays busy (marked every second) for 95 s: the other three widths come one per 30 s floor, never two within 30 s.
        var renderedAt = new List<double>();
        for (var i = 0; i < 95; i++)
        {
            var done = store.PrerendersDone;
            await StepAsync(time, store, activity, busy: true);
            if (store.PrerendersDone > done) renderedAt.Add(time.Seconds);
        }
        renderedAt.Should().HaveCount(3, "one render per 30 s of continuous playback");
        renderedAt.Zip(renderedAt.Skip(1), (a, b) => b - a).Should().OnlyContain(gap => gap >= 30 && gap <= 32, "the floor's 30 s apart (and a step)");
        store.PrerendersPending.Should().Be(0);
        store.RendersStarted.Should().Be(4);
    }

    [Fact]
    public async Task An_unexpected_failure_is_logged_and_the_only_worker_backs_off_and_goes_on()
    {
        // Any error, not only IO / access / cancellation / rejected-artwork ones, must leave the worker running (else nothing more is
        // pre-rendered for the process lifetime): it counts the failure, backs off 5 s and renders the rest. The back-off is the failing
        // key's — its widths are put off 5 s (the failed one too, tried again then); with no other key queued the worker waits for that.
        using var harness = Harness();
        var time = new ManualHoldTime();
        harness.Options.PrerenderTime = time;
        var store = harness.NewStore();
        var failed = 0;
        store.PrerenderFault = (_, _) => { if (Interlocked.Increment(ref failed) == 1) throw new InvalidOperationException("an unexpected failure"); };
        await store.IngestFromBytesAsync(TestImages.Split(2000, 3000, SKColors.Teal, SKColors.Black, 0.4), CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderFailures == 1 && time.Armed == 1, "the first render failed and its key backs off", TimeSpan.FromSeconds(30));
        store.PrerendersDone.Should().Be(0, "the failed width and its key's other widths are put off, not done with");
        store.PrerendersPending.Should().Be(4);
        time.Advance(ArtworkStore.PrerenderBackoff.TotalSeconds);
        for (var done = 1; done <= 4; done++)
        {
            var expected = done;
            await EngineTestSupport.WaitUntilAsync(() => store.PrerendersDone == expected && time.Armed == 1, $"render {expected} after the back-off", TimeSpan.FromSeconds(30));
            time.Advance(ArtworkStoreOptions.PrerenderRestFloor.TotalSeconds);
        }
        store.PrerendersPending.Should().Be(0);
        store.RendersStarted.Should().Be(4, "the four widths, the one that failed included, once its key's back-off ended");
        store.PrerenderFailures.Should().Be(1);
    }

    /******************************************************************
     *  Per-key back-off; the renderer's pause doubles and resets; a render in flight yields
     ******************************************************************/

    /// <summary> One width (342) per key: one render per ingested image. </summary>
    private static (ArtworkStoreHarness Harness, ManualHoldTime Time) OneWidth(PlaybackActivity? activity = null, ManualHoldTime? time = null)
    {
        var harness = new ArtworkStoreHarness();
        harness.Options.PrerenderWidths = [342];
        time ??= new ManualHoldTime();
        harness.Options.PrerenderTime = time;
        harness.Activity = activity;
        return (harness, time);
    }

    private static Task<ArtworkIngestResult> IngestAsync(ArtworkStore store, SKColor color)
        => store.IngestFromBytesAsync(TestImages.Split(1000, 1500, color, SKColors.Black, 0.3), CancellationToken.None);

    /// <summary> Steps <paramref name="time"/> by <paramref name="seconds"/> at a time until <paramref name="done"/> holds, at most <paramref name="limit"/> seconds of it. </summary>
    private static async Task<double> StepUntilAsync(ManualHoldTime time, ArtworkStore store, Func<bool> done, double seconds, double limit)
    {
        var stepped = 0.0;
        while (!done())
        {
            if (stepped >= limit - 1e-9) return stepped;
            await EngineTestSupport.WaitUntilAsync(() => time.Armed >= 1 || store.PrerendersPending == 0 || done(), "the worker waits on its clock", TimeSpan.FromSeconds(30));
            if (done()) break;
            time.Advance(seconds);
            stepped += seconds;
        }
        return stepped;
    }

    [Fact]
    public async Task One_bad_key_among_good_ones_backs_off_alone_and_is_skipped_after_three_failures_until_it_changes()
    {
        // A back-off of the whole worker would let a run of one key's failing widths stall the whole backlog. Instead
        // a failing key is put off on its own (5 s, then 10 s) while the good keys render at once, and after its third failure it is skipped
        // until it changes; a request still renders it. Only the rests between renders (50 ms each) are stepped while the good keys go.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var store = harness.NewStore();
        string? bad = null;
        store.PrerenderFault = (key, _) => { if (key == bad) throw new InvalidOperationException("this image cannot be resized"); };
        var good1 = (await IngestAsync(store, SKColors.Teal)).Key;
        bad = (await IngestAsync(store, SKColors.Red)).Key;
        var good2 = (await IngestAsync(store, SKColors.Navy)).Key;
        var good3 = (await IngestAsync(store, SKColors.Olive)).Key;
        var stepped = await StepUntilAsync(time, store, () => store.PrerendersDone == 3, 0.05, 1.0);
        store.RendersStarted.Should().Be(3, $"the good keys render at once, never behind the bad key's back-off ({stepped:0.00} s of rests stepped)");
        store.PrerenderFailures.Should().Be(1, "the bad key failed once and was put off");
        store.PrerendersPending.Should().Be(1, "only the bad key's width waits");
        foreach (var key in new[] { good1, good2, good3 }) store.GetInfo(key).Should().NotBeNull();

        // Its back-off doubles: tried again 5 s after its first failure, then 10 s after its second; the third gives it up.
        await StepUntilAsync(time, store, () => store.PrerenderFailures == 2, 0.05, 6);
        store.PrerenderFailures.Should().Be(2, "tried again once its 5 s were over");
        var second = await StepUntilAsync(time, store, () => store.PrerenderFailures == 3, 0.05, 11);
        store.PrerenderFailures.Should().Be(3);
        second.Should().BeGreaterThan(9.9, "the second back-off is 10 s");
        await EngineTestSupport.WaitUntilAsync(() => store.PrerendersPending == 0, "given up after its third failure");
        store.RendersStarted.Should().Be(3);

        // Skipped while unchanged: a request queues nothing for it (and renders it itself). Changed (its original's content — not when it
        // was last written, which every ingest of the same bytes moves): queued again.
        (await store.OpenVariantAsync(bad!, 342, CancellationToken.None))!.Stream.Dispose();
        store.PrerendersPending.Should().Be(0, "skipped until it changes");
        var original = harness.OriginalPath(bad!);
        await File.WriteAllBytesAsync(original, [.. await File.ReadAllBytesAsync(original), 0]);
        (await store.OpenVariantAsync(bad!, 500, CancellationToken.None))!.Stream.Dispose();
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderFailures == 4, "changed: its widths are queued and tried again");
    }

    [Fact]
    public async Task A_renderer_that_fails_every_key_pauses_5_10_20_40_s_and_a_success_resets_the_pause()
    {
        // Beside the per-key back-off: once two keys failed with no success between, the renderer itself is failing — the worker pauses
        // after each failure, doubling from 5 s; a success starts it over.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var store = harness.NewStore();
        var failing = true;
        store.PrerenderFault = (_, _) => { if (Volatile.Read(ref failing)) throw new InvalidOperationException("the renderer is broken"); };
        for (var i = 0; i < 5; i++) await IngestAsync(store, new SKColor((byte)(40 * i), 80, 160));
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderFailures == 2 && time.Armed == 1, "two keys failed: the worker pauses");
        foreach (var (pause, failures) in new[] { (5.0, 3), (10.0, 4), (20.0, 5) })
        {
            time.Advance(pause - 0.05);
            await Task.Delay(200);
            store.PrerenderFailures.Should().Be(failures - 1, $"still in its {pause} s pause");
            time.Advance(0.05);
            await EngineTestSupport.WaitUntilAsync(() => store.PrerenderFailures == failures && time.Armed == 1, $"after its {pause} s pause, the next attempt failed");
        }
        // The fifth failure's pause is 40 s; the renderer works again: the next key renders and the pause starts over.
        Volatile.Write(ref failing, false);
        var next = await IngestAsync(store, SKColors.White);
        time.Advance(40);
        await EngineTestSupport.WaitUntilAsync(() => store.RendersStarted >= 1, "a success after the 40 s pause");
        await StepUntilAsync(time, store, () => store.PrerendersPending == 0, 0.05, 1);
        await EngineTestSupport.WaitUntilAsync(() => time.Armed == 1, "the last render's rest");
        time.Advance(ArtworkStoreOptions.PrerenderRestFloor.TotalSeconds);
        await EngineTestSupport.WaitUntilAsync(() => time.Armed == 0, "the worker is idle");
        Volatile.Write(ref failing, true);
        await IngestAsync(store, SKColors.Gray);
        await IngestAsync(store, SKColors.Silver);
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderFailures == 7 && time.Armed == 1, "two keys failed again: the worker pauses");
        time.Advance(4.95);
        await Task.Delay(200);
        store.PrerenderFailures.Should().Be(7, "a pause again");
        time.Advance(0.05);
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderFailures == 8, "the pause started over at 5 s after the success (not 80 s)");
        store.GetInfo(next.Key).Should().NotBeNull();
    }

    [Fact]
    public async Task A_render_running_when_a_playback_starts_gives_way_at_once_and_is_done_again_once_playback_is_quiet()
    {
        // Keeping the next render from starting while playback is busy is not enough: a render already running to its end beside the start
        // cost a stress start 0.5 s over "off" (40 ms on another machine). It gives way between its steps when a playback starts: it pauses
        // there and goes on once playback is quiet (it is not stopped and done again). The render is held at its slot here, then a create
        // comes.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var slots = new List<SemaphoreSlim>();
        while (store.VariantSlots.Wait(0)) slots.Add(store.VariantSlots);
        await IngestAsync(store, SKColors.Teal);
        await EngineTestSupport.WaitUntilAsync(() => store.RenderFlights == 1, "the render runs (waiting for its slot)");
        activity.Created();                                       // a playback starts while the render is running
        foreach (var slot in slots) slot.Release();
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderPauses == 1, "the running render gave way");
        await EngineTestSupport.WaitUntilAsync(() => time.Armed == 1, "the worker yields to the start");
        store.RendersStarted.Should().Be(0, "it paused before reading anything");
        store.PrerendersDone.Should().Be(0, "it goes on later");
        await StepUntilAsync(time, store, () => store.PrerendersDone == 1, 0.5, 10);
        store.PrerendersDone.Should().Be(1, "it went on 3 s after the create's 5 s");
        time.Seconds.Should().BeGreaterThanOrEqualTo(PlaybackActivity.CreateSeconds + PlaybackActivity.QuietSeconds - 0.5);
        store.RendersStarted.Should().Be(1);
        store.PrerenderAborts.Should().Be(0, "a pause, not a stop");
    }

    [Fact]
    public async Task Marks_while_playback_stays_busy_are_not_starts_the_floors_render_runs_to_its_end()
    {
        // A start is a create or playback turning busy after quiet — not every tick's mark while it stays busy: the starvation floor's render
        // (one per 30 s of continuous busy) would otherwise never finish beside a long lead.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        activity.Active();
        await IngestAsync(store, SKColors.Teal);
        await EngineTestSupport.WaitUntilAsync(() => time.Armed == 1 && store.PrerenderYields > 0, "the worker yields to playback");
        var slots = new List<SemaphoreSlim>();
        while (store.VariantSlots.Wait(0)) slots.Add(store.VariantSlots);
        for (var i = 0; i < 40 && store.RenderFlights == 0; i++)
        {
            activity.Active();
            time.Advance(1);
            await EngineTestSupport.WaitUntilAsync(() => time.Armed == 1 || store.RenderFlights == 1, "the worker waits again or renders at its floor");
        }
        store.RenderFlights.Should().Be(1, "the floor's render runs (held at its slot)");
        activity.Active();                                        // still busy: a mark, not a start
        foreach (var slot in slots) slot.Release();
        await EngineTestSupport.WaitUntilAsync(() => store.PrerendersDone == 1, "the floor's render finishes");
        store.PrerenderAborts.Should().Be(0);
    }

    [Fact]
    public async Task A_request_that_joined_a_background_render_is_never_kept_waiting_by_a_playback_start()
    {
        // A request never yields: a start pauses a background render, and a request that joins one ends its pauses — the width is made once,
        // for both, with no wait.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var slots = new List<SemaphoreSlim>();
        while (store.VariantSlots.Wait(0)) slots.Add(store.VariantSlots);
        var key = (await IngestAsync(store, SKColors.Teal)).Key;
        await EngineTestSupport.WaitUntilAsync(() => store.RenderFlights == 1, "the background render runs (waiting for its slot)");
        var asked = store.OpenVariantAsync(key, 342, CancellationToken.None);   // joins the background render of 342
        await EngineTestSupport.WaitUntilAsync(() => store.RenderJoins == 1, "the request joined it");
        asked.IsCompleted.Should().BeFalse("it waits with the background render");
        activity.Created();
        foreach (var slot in slots) slot.Release();
        var answer = (await asked)!;
        await answer.Stream.DisposeAsync();
        answer.Width.Should().Be(342);
        store.PrerenderAborts.Should().Be(0);
        store.PrerenderPauses.Should().Be(0, "joined: it does not pause for the start");
        store.RendersStarted.Should().Be(1, "one render, for the worker and the request");
    }

    /******************************************************************
     *  No finished work lost; the floor's progress, and never beside a local lead; a key's failures
     ******************************************************************/

    private static readonly SKColor[] Colors = [SKColors.Teal, SKColors.Navy, SKColors.Olive, SKColors.Maroon, SKColors.Purple, SKColors.Gray, SKColors.Orange];

    /// <summary>
    ///     Runs <paramref name="seconds"/> of the worker's clock in steps of <paramref name="step"/>: <paramref name="each"/> (the clock's
    ///     second) before each step, then the step, then a wait until the worker waits on its clock again (or has nothing left to do).
    /// </summary>
    private static async Task RunAsync(ManualHoldTime time, ArtworkStore store, double seconds, double step, Action<double> each, Func<bool>? until = null)
    {
        var end = time.Seconds + seconds;
        while (time.Seconds < end - 1e-9 && until?.Invoke() != true)
        {
            each(time.Seconds);
            await EngineTestSupport.WaitUntilAsync(() => time.Armed >= 1 || store.PrerendersPending == 0, "the worker waits on its clock", TimeSpan.FromSeconds(30));
            time.Advance(step);
        }
        await EngineTestSupport.WaitUntilAsync(() => time.Armed >= 1 || store.PrerendersPending == 0, "the worker waits on its clock", TimeSpan.FromSeconds(30));
    }

    /// <summary> Each render step as it begins, on the worker's clock (<see cref="ArtworkStore.RenderStepHook"/>). </summary>
    private static List<(string Step, double At)> Steps(ArtworkStore store, ManualHoldTime time, Action<string>? also = null)
    {
        var steps = new List<(string Step, double At)>();
        store.RenderStepHook = (_, step) =>
        {
            lock (steps) steps.Add((step, time.Seconds));
            also?.Invoke(step);
        };
        return steps;
    }

    [Fact]
    public async Task Under_continuous_starts_and_held_requests_the_floors_renders_finish_one_per_30_s_and_none_is_stopped()
    {
        // If any create, or a held request after quiet, could stop the floor's render, a create landing during each floor render would stop
        // every one (5 begun, 5 stopped, none done in 150 s). The floor's render pauses only for a local
        // lead; creates and held requests (here: a create at every step of every render, a create every second and a held request every half
        // second, for 150 s) do not stop it.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var steps = Steps(store, time, step => { if (step != "encoded") activity.Created(); });
        activity.Created();
        for (var i = 0; i < 6; i++) await IngestAsync(store, Colors[i]);
        var doneAt = new List<double>();
        await RunAsync(time, store, 150, 0.5, now =>
        {
            activity.Active();
            if (Math.Abs(now % 1) < 1e-9) activity.Created();
            if (doneAt.Count < store.PrerendersDone) doneAt.Add(now);
        });
        store.PrerenderAborts.Should().Be(0, "no floor render is stopped");
        doneAt.Should().HaveCountGreaterThanOrEqualTo(4, "the backlog advances one width per 30 s of busy playback");
        doneAt.Zip(doneAt.Skip(1), (a, b) => b - a).Should().OnlyContain(gap => gap >= 29.5 && gap <= 31.5, "one per floor");
        store.RendersStarted.Should().Be(store.PrerendersDone, "nothing is rendered twice");
        lock (steps) steps.Count(s => s.Step == "decode").Should().Be(store.RendersStarted, "each decode once");
    }

    [Fact]
    public async Task The_floors_render_never_runs_beside_a_local_lead_and_goes_on_in_the_moment_after_it()
    {
        // Inside a 33 s stress lead the floor's render would be the only one (0.65-0.73 CPU-s), so it waits for a moment
        // with no local lead before each of its steps. Busy from 0 s (held requests), a local lead from 25 s to 45 s: the floor releases the
        // render at 30 s, and its first step comes 1 s after the lead's last mark.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var steps = Steps(store, time);
        activity.Active();
        await IngestAsync(store, SKColors.Teal);
        await RunAsync(time, store, 60, 0.25, now =>
        {
            activity.Active();
            if (now >= 25 && now < 45) activity.LeadActive();
        }, () => store.PrerendersDone == 1);
        store.PrerendersDone.Should().Be(1);
        lock (steps)
        {
            steps.Should().NotBeEmpty();
            steps.Min(s => s.At).Should().BeGreaterThanOrEqualTo(45 + PlaybackActivity.LeadQuietSeconds - 0.25, "no step beside the local lead");
            steps.Max(s => s.At).Should().BeLessThan(47.5, "it went on in the moment after the lead");
        }
        store.PrerenderAborts.Should().Be(0);
    }

    [Fact]
    public async Task With_local_leads_that_never_leave_a_moment_the_floors_render_still_advances_one_step_a_minute()
    {
        // The stated bound: a host whose local leads never leave a moment free still makes its backlog — one render step per minute
        // (PrerenderLeadGapBound) after the floor; a step is one read, decode, resize or encode of one image.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var steps = Steps(store, time);
        activity.LeadActive();
        await IngestAsync(store, SKColors.Teal);
        await RunAsync(time, store, 300, 0.5, _ => activity.LeadActive(), () => store.PrerendersDone == 1);
        store.PrerendersDone.Should().Be(1, "the backlog advances");
        var bound = ArtworkStore.PrerenderLeadGapBound.TotalSeconds;
        var floor = ArtworkStore.PrerenderStarvationFloor.TotalSeconds;
        lock (steps)
        {
            var at = steps.Where(s => s.Step is "read" or "decode" or "resize" or "encode").Select(s => s.At).ToList();
            at.Should().HaveCount(4);
            at[0].Should().BeInRange(floor + bound - 0.5, floor + bound + 1, "the floor, then one minute for the first step");
            at.Zip(at.Skip(1), (a, b) => b - a).Should().OnlyContain(gap => gap >= bound - 0.5 && gap <= bound + 1, "one step a minute");
        }
    }

    [Fact]
    public async Task A_start_during_the_encode_keeps_the_finished_variant()
    {
        // A yield check after the encode, just before the write, would throw the finished variant away on a start during the encode
        // (decode, resize and encode done again later). The variant is written at once.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var steps = Steps(store, time, step => { if (step == "encode") activity.Created(); });
        await IngestAsync(store, SKColors.Teal);
        await EngineTestSupport.WaitUntilAsync(() => store.PrerendersDone == 1, "written at once", TimeSpan.FromSeconds(30));
        time.Seconds.Should().Be(0, "no clock moved: it did not wait for the start to end");
        store.RendersStarted.Should().Be(1);
        store.PrerenderPauses.Should().Be(0, "nothing was left to pause for");
        store.PrerenderAborts.Should().Be(0);
        harness.Variants().Should().ContainSingle();
    }

    [Fact]
    public async Task A_start_between_steps_pauses_the_render_which_then_goes_on_without_doing_any_step_again()
    {
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var started = 0;
        var steps = Steps(store, time, step => { if (step == "resize" && Interlocked.Exchange(ref started, 1) == 0) activity.Created(); });
        await IngestAsync(store, SKColors.Teal);
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderPauses == 1 && time.Armed == 1, "paused after its resize", TimeSpan.FromSeconds(30));
        store.PrerendersDone.Should().Be(0);
        await StepUntilAsync(time, store, () => store.PrerendersDone == 1, 0.5, 12);
        store.PrerendersDone.Should().Be(1, "it went on once playback was quiet");
        time.Seconds.Should().BeGreaterThanOrEqualTo(PlaybackActivity.CreateSeconds + PlaybackActivity.QuietSeconds - 0.5);
        lock (steps)
        {
            foreach (var step in new[] { "read", "decode", "resize", "encode", "encoded" })
                steps.Count(s => s.Step == step).Should().Be(1, $"{step}: once — what it made before the pause was kept");
        }
        store.RendersStarted.Should().Be(1);
        store.PrerenderAborts.Should().Be(0);
    }

    [Fact]
    public async Task A_paused_render_gives_its_slot_back_so_a_requests_render_of_another_image_goes_at_once()
    {
        // A paused background render keeps its decoded image, not its render slot: with one slot, a player's request for another image's width
        // is rendered while the background render waits for playback.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        harness.Options.VariantConcurrency = 1;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var other = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Olive, SKColors.Black, 0.3), CancellationToken.None)).Key;
        await EngineTestSupport.WaitUntilAsync(() => store.PrerendersDone == 1, "the first image's width is made", TimeSpan.FromSeconds(30));
        await StepUntilAsync(time, store, () => time.Armed == 0 && store.PrerendersPending == 0, 0.05, 1);   // past its rest
        var started = 0;
        Steps(store, time, step => { if (step == "decode" && Interlocked.Exchange(ref started, 1) == 0) activity.Created(); });
        await IngestAsync(store, SKColors.Teal);
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderPauses == 1 && time.Armed == 1, "the second image's render paused", TimeSpan.FromSeconds(30));
        var answer = (await store.OpenVariantAsync(other, 500, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)))!;
        await answer.Stream.DisposeAsync();
        (answer.Width, answer.Substitute).Should().Be((500, false), "rendered in the slot the paused render gave back");
        time.Seconds.Should().BeLessThan(PlaybackActivity.CreateSeconds, "not after the start");
        store.PrerendersDone.Should().Be(1, "the paused render still waits");
    }

    [Fact]
    public async Task The_rest_after_a_paused_render_counts_its_working_time_not_its_pause()
    {
        // The rest after a render is the pacing times its own time; a render paused 8 s for a start is not 8 s of work (a 16 s rest would stall
        // the backlog after every start).
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var started = 0;
        var steps = Steps(store, time, step => { if (step == "decode" && Interlocked.Exchange(ref started, 1) == 0) activity.Created(); });
        await IngestAsync(store, SKColors.Teal);
        await IngestAsync(store, SKColors.Navy);
        await StepUntilAsync(time, store, () => store.PrerendersDone == 2, 0.05, 12);
        store.PrerendersDone.Should().Be(2);
        lock (steps)
        {
            var firstDone = steps.First(s => s.Step == "encoded").At;
            var secondRead = steps.Where(s => s.Step == "read").Select(s => s.At).Last();
            (secondRead - firstDone).Should().BeLessThan(1, "the rest is the floor's 50 ms, not twice the pause");
        }
    }

    [Fact]
    public async Task A_request_that_joins_a_paused_background_render_ends_the_pause_at_once()
    {
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var started = 0;
        Steps(store, time, step => { if (step == "decode" && Interlocked.Exchange(ref started, 1) == 0) activity.Created(); });
        var key = (await IngestAsync(store, SKColors.Teal)).Key;
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderPauses == 1 && time.Armed == 1, "paused", TimeSpan.FromSeconds(30));
        var answer = (await store.OpenVariantAsync(key, 342, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)))!;
        await answer.Stream.DisposeAsync();
        answer.Width.Should().Be(342);
        time.Seconds.Should().Be(0, "no clock moved: the request did not wait for playback");
        store.RendersStarted.Should().Be(1, "one render, for both");
        store.RenderJoins.Should().Be(1);
    }

    [Fact]
    public async Task A_keys_failures_count_in_a_row_a_render_that_works_starts_them_over_and_a_deleted_key_leaves_nothing()
    {
        // Failures count in a row: a success resets them, or three failures ever (not in a row) would give a key up. Two failures,
        // a success, two failures, then successes: never given up, every width made. Then a deleted key keeps no record.
        var harness = new ArtworkStoreHarness();
        harness.Options.PrerenderWidths = [342, 500, 780];
        var time = new ManualHoldTime();
        harness.Options.PrerenderTime = time;
        using var cleanup = harness;
        var store = harness.NewStore();
        var outcomes = new Queue<bool>([false, false, true, false, false, true, true]);
        store.PrerenderFault = (_, _) =>
        {
            bool ok;
            lock (outcomes) ok = outcomes.Count == 0 || outcomes.Dequeue();
            if (!ok) throw new InvalidOperationException("this image cannot be resized");
        };
        var key = (await IngestAsync(store, SKColors.Teal)).Key;
        await StepUntilAsync(time, store, () => store.PrerendersPending == 0, 0.25, 120);
        store.PrerenderFailures.Should().Be(4);
        store.KeyGivenUp(key).Should().BeFalse("never three failures in a row");
        harness.Variants().Should().HaveCount(3, "every width made");
        store.KeyFailureCount(key).Should().Be(0, "its last render worked");

        // A failing key, then deleted: nothing is kept of it. (The worker rests after its last render first: on its clock.)
        await EngineTestSupport.WaitUntilAsync(() => time.Armed == 1, "the worker rests after its last render");
        time.Advance(1);
        var outcome = new Queue<bool>([false]);
        store.PrerenderFault = (_, _) => { lock (outcome) if (outcome.Count > 0 && !outcome.Dequeue()) throw new InvalidOperationException("no"); };
        var other = (await IngestAsync(store, SKColors.Navy)).Key;
        await EngineTestSupport.WaitUntilAsync(() => store.KeyFailureCount(other) == 1, "it failed once", TimeSpan.FromSeconds(30));
        (await store.DeleteOriginalAsync(other, TimeSpan.Zero, CancellationToken.None)).Should().BeTrue();
        store.KeyFailureCount(other).Should().Be(0, "a deleted key's record goes with it");
    }

    [Fact]
    public async Task An_ingest_of_the_same_bytes_does_not_forgive_a_key_given_up()
    {
        // "Until it changes" must not read when the original was last written — every ingest of the same bytes (a rescan) moves that, so
        // each rescan would forgive a key that keeps failing. The original is named by its content: it has not changed.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var store = harness.NewStore();
        var bytes = TestImages.Split(1000, 1500, SKColors.Red, SKColors.Black, 0.3);
        store.PrerenderFault = (_, _) => throw new InvalidOperationException("this image cannot be resized");
        var key = (await store.IngestFromBytesAsync(bytes, CancellationToken.None)).Key;
        await StepUntilAsync(time, store, () => store.KeyGivenUp(key), 0.25, 30);
        store.KeyGivenUp(key).Should().BeTrue();
        var written = File.GetLastWriteTimeUtc(harness.OriginalPath(key));

        harness.Time.Offset += TimeSpan.FromMinutes(5);
        (await store.IngestFromBytesAsync(bytes, CancellationToken.None)).Key.Should().Be(key, "the same bytes: the same key");
        File.GetLastWriteTimeUtc(harness.OriginalPath(key)).Should().BeAfter(written, "the ingest restarted its grace period");
        (await store.OpenVariantAsync(key, 500, CancellationToken.None))!.Stream.Dispose();
        await Task.Delay(200);
        store.PrerendersPending.Should().Be(0, "still given up: its content did not change");
        store.PrerenderFailures.Should().Be(PrerenderKeyGiveUpCount());
        store.KeyGivenUp(key).Should().BeTrue();
    }

    private static int PrerenderKeyGiveUpCount() => ArtworkStore.PrerenderKeyGiveUp;

    [Fact]
    public async Task Giving_a_key_up_drops_its_put_off_widths_and_none_is_tried_again()
    {
        // With one width per key, a give-up that left the key's other put-off widths queued (to fail again past it) would go unseen.
        // Three widths, every render of the key fails.
        var harness = new ArtworkStoreHarness();
        harness.Options.PrerenderWidths = [342, 500, 780];
        var time = new ManualHoldTime();
        harness.Options.PrerenderTime = time;
        using var cleanup = harness;
        var store = harness.NewStore();
        store.PrerenderFault = (_, _) => throw new InvalidOperationException("this image cannot be resized");
        var key = (await IngestAsync(store, SKColors.Teal)).Key;
        await StepUntilAsync(time, store, () => store.KeyGivenUp(key), 0.25, 30);
        store.KeyGivenUp(key).Should().BeTrue();
        await EngineTestSupport.WaitUntilAsync(() => store.PrerendersPending == 0, "its put-off widths are done with too");
        await StepUntilAsync(time, store, () => store.PrerenderFailures > PrerenderKeyGiveUpCount(), 1, 300);
        store.PrerenderFailures.Should().Be(PrerenderKeyGiveUpCount(), "none of its widths is tried again");
        store.PrerendersPending.Should().Be(0);
    }

    [Fact]
    public async Task A_second_create_while_a_render_pauses_keeps_it_paused_until_that_create_is_over()
    {
        // A render paused by a create goes on 3 s after the create's 5 s — or after a later create's, when another playback starts meanwhile
        // (for an in-flight render a create is always a start: busy is what pauses it).
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var started = 0;
        var steps = Steps(store, time, step => { if (step == "decode" && Interlocked.Exchange(ref started, 1) == 0) activity.Created(); });
        await IngestAsync(store, SKColors.Teal);
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderPauses == 1 && time.Armed == 1, "paused", TimeSpan.FromSeconds(30));
        await RunAsync(time, store, 20, 0.5, now => { if (Math.Abs(now - 4) < 1e-9) activity.Created(); }, () => store.PrerendersDone == 1);
        store.PrerendersDone.Should().Be(1);
        lock (steps)
        {
            steps.Single(s => s.Step == "resize").At.Should().BeGreaterThanOrEqualTo(4 + PlaybackActivity.CreateSeconds + PlaybackActivity.QuietSeconds - 0.5,
                "the second create (at 4 s) kept it paused to 12 s");
        }
    }

    /******************************************************************
     *  "Changed" is the original's content, for the request memo AND the worker's give-up
     ******************************************************************/

    /// <summary> Whether width <paramref name="width"/> of <paramref name="key"/> is on disk (either format). </summary>
    private static bool Made(ArtworkStoreHarness harness, string key, int width)
        => File.Exists(ArtworkStore.VariantPath(harness.Root, key, width, ArtworkFormat.Webp))
           || File.Exists(ArtworkStore.VariantPath(harness.Root, key, width, ArtworkFormat.Png));

    /******************************************************************
     *  A rejected decode is the key's failure
     ******************************************************************/

    [Fact]
    public async Task A_rejected_decode_counts_as_the_keys_failure_so_two_failures_and_a_rejection_give_the_key_up()
    {
        // A render whose decode was rejected (RenderAsync's null) is not a made image and must not start the key's failures over, or a key
        // that failed twice and then could not be decoded would never be given up, and a broken original would be tried for ever.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var store = harness.NewStore();
        var attempts = 0;
        store.PrerenderFault = (k, _) =>                         // the store's only key
        {
            if (Interlocked.Increment(ref attempts) <= 2) throw new InvalidOperationException("this image cannot be resized");
            File.WriteAllBytes(harness.OriginalPath(k), [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07]);   // the third: not an image any more
        };
        var key = (await IngestAsync(store, SKColors.Teal)).Key;
        await StepUntilAsync(time, store, () => store.KeyGivenUp(key), 0.25, 40);
        store.KeyGivenUp(key).Should().BeTrue("two failures and a rejected decode are three in a row");
        store.KeyFailureCount(key).Should().Be(3);
        store.PrerenderFailures.Should().Be(3);
        harness.Variants().Should().BeEmpty("nothing was made");

        // A request still gets no image (not an error) for an original that cannot be decoded.
        (await store.OpenVariantAsync(key, 500, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_key_whose_every_decode_is_rejected_backs_off_and_is_given_up_after_three_never_counted_as_made()
    {
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var store = harness.NewStore();
        store.PrerenderFault = (k, _) => File.WriteAllBytes(harness.OriginalPath(k), [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07]);   // the only key
        var key = (await IngestAsync(store, SKColors.Navy)).Key;
        await StepUntilAsync(time, store, () => store.KeyFailureCount(key) == 1, 0.25, 5);
        store.KeyFailureCount(key).Should().Be(1, "the first rejection is a failure");
        var second = await StepUntilAsync(time, store, () => store.KeyFailureCount(key) == 2, 0.25, 10);
        second.Should().BeGreaterThan(4.9, "its back-off is the key's (5 s)");
        await StepUntilAsync(time, store, () => store.KeyGivenUp(key), 0.25, 15);
        store.KeyGivenUp(key).Should().BeTrue();
        store.RendersStarted.Should().Be(3);
    }

    /******************************************************************
     *  y2: a paused render's slot and deadline
     ******************************************************************/

    [Fact]
    public async Task A_paused_render_that_goes_on_gives_its_render_slot_back_when_it_ends()
    {
        // A render re-takes its slot after a pause and must give it back when it ends: a few leaked slots would starve every render, a
        // player's requests included.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        harness.Options.VariantConcurrency = 1;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var started = 0;
        Steps(store, time, step => { if (step == "decode" && Interlocked.Exchange(ref started, 1) == 0) activity.Created(); });
        await IngestAsync(store, SKColors.Teal);
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderPauses == 1 && time.Armed == 1, "paused after its decode", TimeSpan.FromSeconds(30));
        await StepUntilAsync(time, store, () => store.PrerendersDone == 1, 0.5, 12);
        store.PrerendersDone.Should().Be(1, "it went on once playback was quiet");
        harness.Variants().Should().HaveCount(1);
        store.VariantSlots.CurrentCount.Should().Be(1, "the slot it re-took after its pause is given back");

        // So a player's request for another image renders at once.
        Steps(store, time);
        var other = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Olive, SKColors.Black, 0.3), CancellationToken.None)).Key;
        var answer = await store.OpenVariantAsync(other, 500, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        answer.Should().NotBeNull();
        await answer!.Stream.DisposeAsync();
        answer.Width.Should().Be(500);
    }

    [Fact]
    public async Task A_paused_renders_deadline_does_not_run_while_it_pauses()
    {
        // The render's 2 min deadline is on an injected clock. Paused for 3 min of that clock, it goes on and makes its image; a deadline
        // that ran during the pause would have ended it.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var deadlines = new ManualTimeProvider();
        harness.Options.RenderTime = deadlines;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var started = 0;
        Steps(store, time, step => { if (step == "decode" && Interlocked.Exchange(ref started, 1) == 0) activity.Created(); });
        await IngestAsync(store, SKColors.Teal);
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderPauses == 1 && time.Armed == 1, "paused after its decode", TimeSpan.FromSeconds(30));
        deadlines.Advance(TimeSpan.FromMinutes(3));
        await StepUntilAsync(time, store, () => store.PrerendersDone == 1, 0.5, 12);
        store.PrerendersDone.Should().Be(1);
        harness.Variants().Should().HaveCount(1, "the image was made: the deadline counts working time only");
        store.RendersStarted.Should().Be(1);
        store.PrerenderFailures.Should().Be(0);

        // Positive control: the same deadline running out while the render works ends it (made later, by the next try or a request).
        var (harness2, time2) = OneWidth();
        using var cleanup2 = harness2;
        var deadlines2 = new ManualTimeProvider();
        harness2.Options.RenderTime = deadlines2;
        var store2 = harness2.NewStore();
        store2.RenderStepHook = (_, step) => { if (step == "resize") deadlines2.Advance(TimeSpan.FromMinutes(3)); };
        await IngestAsync(store2, SKColors.Navy);
        await StepUntilAsync(time2, store2, () => store2.PrerendersPending == 0, 0.25, 5);
        harness2.Variants().Should().BeEmpty("a render past its deadline is ended");
    }

    [Fact]
    public async Task A_paused_renders_deadline_runs_again_once_it_goes_on()
    {
        // The deadline is set aside while a render pauses
        // and armed again as it goes on (ArtworkStore: deadline.CancelAfter(RenderDeadline) after the pause). A render that went on past its
        // whole 2 min of working time is ended — one left without a deadline after its pause would run for ever.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        harness.Options.VariantConcurrency = 1;
        var deadlines = new ManualTimeProvider();
        harness.Options.RenderTime = deadlines;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var started = 0;
        Steps(store, time, step =>
        {
            if (step == "decode" && Interlocked.Exchange(ref started, 1) == 0) activity.Created();
            if (step == "resize") deadlines.Advance(TimeSpan.FromMinutes(3));   // after the pause: its working time runs out
        });
        await IngestAsync(store, SKColors.Teal);
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderPauses == 1 && time.Armed == 1, "paused after its decode", TimeSpan.FromSeconds(30));
        await StepUntilAsync(time, store, () => store.PrerendersPending == 0, 0.5, 12);
        store.PrerendersPending.Should().Be(0, "the render went on and ended");
        harness.Variants().Should().BeEmpty("its deadline, armed again after the pause, ended it");
        store.RendersStarted.Should().Be(1);
        store.VariantSlots.CurrentCount.Should().Be(1, "the render slot is given back");
    }

    [Fact]
    public void The_render_deadline_runs_on_the_system_clock_by_default()
    {
        // RenderTime is a test seam — null by default, so a
        // render's deadline runs on TimeProvider.System (ArtworkStore: `_options.RenderTime ?? TimeProvider.System`). A default left set to
        // a clock that never fires would leave every production render without a deadline.
        new ArtworkStoreOptions().RenderTime.Should().BeNull("production renders time their deadline on the system clock");
        using var harness = new ArtworkStoreHarness();
        harness.Options.RenderTime.Should().BeNull("the harness keeps the default unless a test injects a clock");
    }

    /******************************************************************
     *  a3: a render whose original vanished is neither made nor a failure
     ******************************************************************/

    [Fact]
    public async Task A_render_whose_original_vanished_is_neither_made_nor_a_failure()
    {
        // A background render answers null only when the original
        // is gone. That is not a made image: the key's failures are kept (ArtworkStore: `made = … != null`, and only a made render forgives
        // the key). Two widths of one key: two rejected decodes (both widths then wait out the key's back-off), the original vanishes before
        // the third try (one width: a null render), and is back — still not an image, the same bytes — for the fourth (the other width):
        // that ONE more rejection gives the key up. Had the null render counted as made, the key would have started over (one failure).
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        harness.Options.PrerenderWidths = [342, 500];
        var store = harness.NewStore();
        byte[] corrupt = [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07];
        var attempts = 0;
        var failuresBeforeFourth = -1;
        store.PrerenderFault = (k, _) =>                         // the store's only key
        {
            var attempt = Interlocked.Increment(ref attempts);
            if (attempt == 3)
            {
                File.Delete(harness.OriginalPath(k));           // gone before the third try
                return;
            }
            if (attempt == 4) failuresBeforeFourth = store.KeyFailureCount(k);
            File.WriteAllBytes(harness.OriginalPath(k), corrupt);                                // not an image (back as it was for the fourth)
        };
        var key = (await IngestAsync(store, SKColors.Teal)).Key;
        await StepUntilAsync(time, store, () => store.KeyGivenUp(key), 0.25, 40);
        Volatile.Read(ref attempts).Should().Be(4);
        failuresBeforeFourth.Should().Be(2, "the try that met no original neither failed nor forgave the key");
        store.KeyGivenUp(key).Should().BeTrue("its two failures were kept: one more rejection gives it up");
        store.KeyFailureCount(key).Should().Be(3);
        store.RendersStarted.Should().Be(3, "the vanished original's try read nothing");
        harness.Variants().Should().BeEmpty();
        store.KeyRejected(key).Should().BeTrue("requests answer it 'no image' without decoding it");
    }

    /******************************************************************
     *  y3: a render paused by a start becomes the floor's
     ******************************************************************/

    [Fact]
    public async Task A_render_that_began_on_quiet_playback_and_was_paused_by_a_start_finishes_as_the_floors_while_playback_stays_busy()
    {
        // Beside a render that BEGINS after the 30 s yield: a render running when a start comes pauses for what is left of the floor, then
        // goes on as the floor's (no local lead here):
        // under starts that never stop it finishes ~30 s later instead of never.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var busy = false;
        var steps = Steps(store, time, step => { if (step == "decode") { busy = true; activity.Created(); } });
        await IngestAsync(store, SKColors.Teal);
        await RunAsync(time, store, 60, 0.5, now =>
        {
            if (!busy) return;
            activity.Active();
            if (Math.Abs(now % 1) < 1e-9) activity.Created();
        }, () => store.PrerendersDone == 1);
        store.PrerendersDone.Should().Be(1, "the floor's render finishes while playback stays busy");
        store.PrerenderAborts.Should().Be(0);
        lock (steps)
        {
            var decode = steps.Single(s => s.Step == "decode").At;
            var resize = steps.Single(s => s.Step == "resize").At;
            (resize - decode).Should().BeInRange(ArtworkStore.PrerenderStarvationFloor.TotalSeconds - 1, ArtworkStore.PrerenderStarvationFloor.TotalSeconds + 1.5,
                                                 "paused for the floor, then on as the floor's");
            steps.Count(s => s.Step == "decode").Should().Be(1, "nothing done twice");
        }
    }

    [Fact]
    public async Task A_floor_render_does_not_pause_for_busy_playback_without_a_local_lead()
    {
        // Once a render is the floor's it waits for a LOCAL LEAD
        // only (ArtworkStore: `Floor && _activity.LeadBusyFor > 0`). Playback stays busy here (creates and held requests) with no local lead:
        // after the one pause that made it the floor's, its later steps never pause again.
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var busy = false;
        TimeSpan? busyAtEncode = null, leadAtEncode = null;
        Steps(store, time, step =>
        {
            if (step == "decode") { busy = true; activity.Created(); }
            if (step == "encode") { busyAtEncode = activity.BusyFor; leadAtEncode = activity.LeadBusyFor; }
        });
        await IngestAsync(store, SKColors.Teal);
        await RunAsync(time, store, 60, 0.5, now =>
        {
            if (!busy) return;
            activity.Active();
            if (Math.Abs(now % 1) < 1e-9) activity.Created();
        }, () => store.PrerendersDone == 1);
        store.PrerendersDone.Should().Be(1);
        busyAtEncode.Should().BeGreaterThan(TimeSpan.Zero, "the setting: playback still busy at the floor render's next step");
        leadAtEncode.Should().Be(TimeSpan.Zero, "the setting: no local lead");
        store.PrerenderPauses.Should().Be(1, "the pause that made it the floor's, and none after: busy playback without a local lead");
    }

    [Fact]
    public async Task The_time_a_width_waited_before_its_render_counts_toward_the_floor_of_its_pause()
    {
        // A width that already waited ~21 s for busy playback before its render began (on quiet)
        // is paused by a start only for the rest of the floor (~9 s), not a whole floor again (up to twice the floor in all).
        var (harness, time) = OneWidth();
        using var cleanup = harness;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        var store = harness.NewStore();
        var busy = false;
        var steps = Steps(store, time, step => { if (step == "decode") { busy = true; activity.Created(); } });
        activity.Active();
        await IngestAsync(store, SKColors.Teal);
        await RunAsync(time, store, 90, 0.5, now =>
        {
            if (now < 18) activity.Active();                      // busy playback for 18 s (+3 s to quiet): the width waits
            else if (busy)
            {
                activity.Active();                                // from the render's decode on: busy for good
                if (Math.Abs(now % 1) < 1e-9) activity.Created();
            }
        }, () => store.PrerendersDone == 1);
        store.PrerendersDone.Should().Be(1);
        lock (steps)
        {
            var read = steps.Single(s => s.Step == "read").At;
            var decode = steps.Single(s => s.Step == "decode").At;
            var resize = steps.Single(s => s.Step == "resize").At;
            read.Should().BeGreaterThanOrEqualTo(18, "the width waited for quiet playback");
            var floor = ArtworkStore.PrerenderStarvationFloor.TotalSeconds;
            (resize - decode).Should().BeLessThan(floor - 10, "the wait before the render counts toward the floor");
            resize.Should().BeLessThanOrEqualTo(floor + 2, "the width's whole wait is about one floor");
        }
    }

    /******************************************************************
     *  y4: a key's content is its info too
     ******************************************************************/

    [Fact]
    public async Task A_key_given_up_is_forgiven_when_its_info_changes_even_with_its_originals_length_unchanged()
    {
        // "Changed" means its info (rebuilt with a new analysis) or its original's length.
        // Here the info alone changes: a logo's info written before tones, analyzed again on its next touch (the original is not touched).
        using var harness = new ArtworkStoreHarness();
        var key = (await harness.Store.IngestFromBytesAsync(TestImages.Logo(1000, 300, SKColors.White), CancellationToken.None)).Key;
        var infoPath = harness.OriginalPath(key) + ".json";
        var old = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(await File.ReadAllTextAsync(infoPath))!;
        old.Remove("tone");
        old.Remove("version");
        await File.WriteAllTextAsync(infoPath, JsonSerializer.Serialize(old));
        var length = new FileInfo(harness.OriginalPath(key)).Length;

        harness.Options.PrerenderWidths = [342];
        var time = new ManualHoldTime();
        harness.Options.PrerenderTime = time;
        var store = harness.NewStore();
        store.PrerenderFault = (_, _) => throw new InvalidOperationException("this image cannot be resized");   // every background try of it
        (await store.OpenVariantAsync(key, 500, CancellationToken.None))!.Stream.Dispose();     // queues Home's 342 (the request makes 500)
        await StepUntilAsync(time, store, () => store.KeyGivenUp(key), 0.25, 30);
        store.KeyGivenUp(key).Should().BeTrue();
        store.PrerenderFailures.Should().Be(3);

        (await store.TouchAsync(key, CancellationToken.None))!.Version.Should().Be(ArtworkInfo.CurrentVersion, "its info is analyzed again");
        new FileInfo(harness.OriginalPath(key)).Length.Should().Be(length, "the original did not change");
        (await store.OpenVariantAsync(key, 780, CancellationToken.None))!.Stream.Dispose();     // queues 342 again: its key changed
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderFailures == 4, "forgiven: its info changed, so it is tried again", TimeSpan.FromSeconds(30));
        store.KeyGivenUp(key).Should().BeFalse();
    }

    [Fact]
    public async Task An_original_given_up_after_rejected_decodes_then_repaired_at_the_same_length_is_served_at_the_next_ask_and_its_other_widths_are_made()
    {
        // Every background render first garbles the original IN PLACE at its own length (its info untouched),
        // so each decode is rejected until the worker gives the key up ("failed 3 times; it is skipped until it changes"). Then the original's
        // bytes come back: the same length, the same info. Reading "changed" from info + length alone, the request memo would answer no image
        // (404) and the give-up would stay until a restart. Both read the original's content: the next ask is 200, and the worker — its give-up
        // forgiven — makes the key's OTHER widths (the request makes only its own).
        var harness = new ArtworkStoreHarness();
        harness.Options.PrerenderWidths = [342, 500, 780];
        var time = new Playback.ManualHoldTime();
        harness.Options.PrerenderTime = time;
        using var cleanup = harness;
        var store = harness.NewStore();
        byte[]? healthy = null;
        store.PrerenderFault = (k, _) =>
        {
            var path = harness.OriginalPath(k);
            var bytes = File.ReadAllBytes(path);
            if (bytes.Any(b => b != 0)) healthy ??= bytes;                 // the first try sees the ingested original
            File.WriteAllBytes(path, new byte[bytes.Length]);              // garbled in place, the same length
        };
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Navy, SKColors.Black, 0.3), CancellationToken.None)).Key;
        await StepUntilAsync(time, store, () => store.KeyGivenUp(key), 0.25, 60);
        store.KeyGivenUp(key).Should().BeTrue("three rejected decodes in a row");
        store.KeyRejected(key).Should().BeTrue("and a request answers it no image without decoding");
        await Playback.EngineTestSupport.WaitUntilAsync(() => store.PrerendersPending == 0, "the given-up key's widths are done with");
        healthy.Should().NotBeNull("the first background try read the healthy original");

        store.PrerenderFault = null;
        var info = File.ReadAllText(ArtworkStore.InfoPath(harness.Root, key));
        File.WriteAllBytes(harness.OriginalPath(key), healthy!);           // repaired in place: the same length, the info untouched
        new FileInfo(harness.OriginalPath(key)).Length.Should().Be(healthy!.Length);
        File.ReadAllText(ArtworkStore.InfoPath(harness.Root, key)).Should().Be(info);

        var asked = await store.OpenVariantAsync(key, 500, CancellationToken.None);
        asked.Should().NotBeNull("the repaired original is served at the next ask (not a 404)");
        await asked!.Stream.DisposeAsync();
        asked.Width.Should().Be(500);

        // The give-up side (required): the worker's record went with the change, so the key's other widths are queued and made.
        await StepUntilAsync(time, store, () => store.PrerendersPending == 0 && Made(harness, key, 342) && Made(harness, key, 780), 0.25, 60);
        store.KeyGivenUp(key).Should().BeFalse("the give-up is forgiven: the original's content changed");
        foreach (var width in new[] { 342, 780 })
            Made(harness, key, width).Should().BeTrue("the worker made width {0} (the request made only 500)", width);
    }
}
