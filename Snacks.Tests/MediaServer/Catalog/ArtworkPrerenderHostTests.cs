using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Playback;
using Snacks.Services;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Catalog;
using Snacks.Tests.MediaServer.Playback;
using Xunit;
using static Snacks.Tests.MediaServer.Accounts.MediaSettingsApi;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     The background artwork pre-render inside the running module: the pre-render switch in the settings is read live (off makes nothing
///     ahead, a render paused for a playback start stops when it goes off), and the media server's lifecycle owns the worker: through a
///     real host (the module's DI singleton store, its hosted services, the settings endpoint) the worker is held INSIDE a background
///     render, just before its write (<see cref="ArtworkStore.RenderStepHook"/> at <c>encoded</c>); then the host stops, or the media
///     server is turned off at runtime; only after that returned is the render let go. No variant may be written after it returned, no
///     further render may begin, and the worker must have ended — a worker never stopped would write the variant late and go on to the
///     next width (late writes re-create deleted work trees). The settings store needs SNACKS_WORK_DIR, so the class joins the
///     environment collection.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class ArtworkPrerenderHostTests
{

    [Fact]
    public async Task The_artwork_pre_render_switch_is_read_live_off_makes_nothing_ahead_and_on_again_does()
    {
        using var work = new TempWorkDir();
        var settings = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
        using var harness = new Snacks.Tests.MediaServer.Catalog.ArtworkStoreHarness();
        harness.Options.PrerenderWidths = Snacks.MediaServer.Catalog.Artwork.ArtworkStoreOptions.HomeWidths;
        harness.Settings = settings;
        var store = harness.NewStore();
        var off = settings.Current.Clone();
        off.ArtworkPrerenderEnabled = false;
        settings.Save(off);
        await store.IngestFromBytesAsync(Snacks.Tests.MediaServer.Catalog.TestImages.Split(2000, 3000, SkiaSharp.SKColors.Teal, SkiaSharp.SKColors.Black, 0.4), CancellationToken.None);
        await Task.Delay(300);
        store.PrerendersPending.Should().Be(0, "off: nothing is queued");
        store.RendersStarted.Should().Be(0, "off: nothing is made ahead (a width is made when asked)");

        var on = settings.Current.Clone();
        on.ArtworkPrerenderEnabled = true;
        settings.Save(on);
        await store.IngestFromBytesAsync(Snacks.Tests.MediaServer.Catalog.TestImages.Split(1800, 2700, SkiaSharp.SKColors.Red, SkiaSharp.SKColors.Navy, 0.5), CancellationToken.None);
        await Snacks.Tests.MediaServer.Playback.EngineTestSupport.WaitUntilAsync(() => store.PrerendersPending == 0 && store.PrerendersDone >= 4, "on again: Home's widths are made ahead",
                                                                               TimeSpan.FromSeconds(30));
        store.RendersStarted.Should().Be(4);
    }

    /******************************************************************
     *  The owner's switch is read again after a yield
     ******************************************************************/

    [Fact]
    public async Task The_pre_render_switched_off_while_the_worker_waits_for_playback_renders_nothing_when_it_wakes()
    {
        using var work = new TempWorkDir();
        var settings = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
        using var harness = new ArtworkStoreHarness();
        harness.Options.PrerenderWidths = [342];
        var time = new ManualHoldTime();
        harness.Options.PrerenderTime = time;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        harness.Settings = settings;
        var store = harness.NewStore();
        activity.Created();                                       // a playback starts: the worker waits 8 s
        await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Teal, SKColors.Black, 0.3), CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => time.Armed == 1 && store.PrerenderYields > 0, "the worker yields to the start");
        var off = settings.Current.Clone();
        off.ArtworkPrerenderEnabled = false;
        settings.Save(off);                                       // switched off while it waits
        time.Advance(PlaybackActivity.CreateSeconds + PlaybackActivity.QuietSeconds + 0.1);
        await EngineTestSupport.WaitUntilAsync(() => store.PrerendersPending == 0, "the width is done with");
        store.RendersStarted.Should().Be(0, "read again when it woke: off — nothing is rendered");
    }

    /******************************************************************
     *  The switch going off while a background render pauses
     ******************************************************************/

    [Fact]
    public async Task A_render_paused_for_a_start_stops_when_the_pre_render_switch_goes_off_and_a_request_that_joined_it_renders_the_width_itself()
    {
        // A paused render keeps what it made; when the owner switches the pre-render off meanwhile it stops (nothing more is rendered in the
        // background), and a request that joined it renders the width on its own.
        using var work = new TempWorkDir();
        var settings = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
        using var harness = new ArtworkStoreHarness();
        harness.Options.PrerenderWidths = [342];
        var time = new ManualHoldTime();
        harness.Options.PrerenderTime = time;
        var activity = new PlaybackActivity(time);
        harness.Activity = activity;
        harness.Settings = settings;
        var store = harness.NewStore();
        var started = 0;
        store.RenderStepHook = (_, step) => { if (step == "decode" && Interlocked.Exchange(ref started, 1) == 0) activity.Created(); };
        var key = (await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Teal, SKColors.Black, 0.3), CancellationToken.None)).Key;
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderPauses == 1 && time.Armed == 1, "paused after its decode", TimeSpan.FromSeconds(30));
        var off = settings.Current.Clone();
        off.ArtworkPrerenderEnabled = false;
        settings.Save(off);
        var answer = (await store.OpenVariantAsync(key, 342, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)))!;
        await answer.Stream.DisposeAsync();
        answer.Width.Should().Be(342);
        await EngineTestSupport.WaitUntilAsync(() => store.PrerenderAborts == 1, "the background render stopped", TimeSpan.FromSeconds(30));
        store.RendersStarted.Should().Be(2, "the stopped background render, then the request's own");
    }

    [Theory]
    [InlineData("host stop")]
    [InlineData("media server turned off")]
    public async Task No_artwork_variant_is_written_after_the_host_stops_or_the_media_server_is_turned_off(string how)
    {
        var harness = await AccountsHarness.StartAsync(services: collection =>
            collection.AddSingleton(new ArtworkStoreOptions { PrerenderWidths = [342, 500], PrerenderPacing = 0 }));
        var workDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR")!;
        using var release = new ManualResetEventSlim();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var store = harness.Services.GetRequiredService<ArtworkStore>();
            var encoded = 0;
            store.RenderStepHook = (_, step) =>
            {
                if (step == "read" && Volatile.Read(ref encoded) > 0) next.TrySetResult();   // a later render began: the first one's write is behind it
                if (step != "encoded" || Interlocked.Increment(ref encoded) != 1) return;
                reached.TrySetResult();
                // Held before its write until the test lets it go — or until the store tells its worker to stop.
                WaitHandle.WaitAny([release.WaitHandle, store.PrerenderStopping.WaitHandle]);
            };
            await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Teal, SKColors.Black, 0.3), CancellationToken.None);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var worker = store.PrerenderWorker;
            var before = Variants(workDir);

            if (how == "host stop") await harness.Host.App.StopAsync();
            else await harness.SetEnabledAsync(false);
            var stoppedAt = DateTime.UtcNow;
            release.Set();
            await Task.WhenAny(worker, next.Task).WaitAsync(TimeSpan.FromSeconds(30));   // the worker ended, or it went on to the next width
            var written = Variants(workDir).Except(before)
                                           .Select(file => $"{Path.GetRelativePath(workDir, file)} (born {File.GetCreationTimeUtc(file):HH:mm:ss.fff})").ToList();

            using (new AssertionScope($"{how} (returned {stoppedAt:HH:mm:ss.fff})"))
            {
                written.Should().BeEmpty("no artwork variant is written after the {0} returned", how);
                next.Task.IsCompleted.Should().BeFalse("no background render begins after the {0}", how);
                worker.IsCompleted.Should().BeTrue("the pre-render worker has ended: it does not outlive the {0}", how);
            }
        }
        finally
        {
            release.Set();
            await harness.DisposeAsync();
        }
    }

    /// <summary>
    ///     The turn-off stops the worker with a width still QUEUED (500, behind the held 342); turning the
    ///     media server on again resumes that backlog, as a worker that is never stopped would by itself. (A stop hook must not ask
    ///     the single-reader channel for its count, which it does not support, inside a state handler whose exceptions are swallowed; and a
    ///     re-ask cannot restart it: the queued pair is already remembered.)
    /// </summary>
    [Fact]
    public async Task A_width_still_queued_when_the_media_server_is_turned_off_is_rendered_once_it_is_turned_on_again()
    {
        var harness = await AccountsHarness.StartAsync(services: collection =>
            collection.AddSingleton(new ArtworkStoreOptions { PrerenderWidths = [342, 500], PrerenderPacing = 0 }));
        var workDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR")!;
        using var release = new ManualResetEventSlim();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var store = harness.Services.GetRequiredService<ArtworkStore>();
            var encoded = 0;
            store.RenderStepHook = (_, step) =>
            {
                if (step != "encoded" || Interlocked.Increment(ref encoded) != 1) return;
                reached.TrySetResult();
                WaitHandle.WaitAny([release.WaitHandle, store.PrerenderStopping.WaitHandle]);
            };
            await store.IngestFromBytesAsync(TestImages.Split(1000, 1500, SKColors.Navy, SKColors.Black, 0.3), CancellationToken.None);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var before = Variants(workDir);
            await harness.SetEnabledAsync(false);
            release.Set();
            await store.PrerenderWorker.WaitAsync(TimeSpan.FromSeconds(30));
            var whileOff = Variants(workDir).Except(before).ToList();
            var pendingWhileOff = store.PrerendersPending;

            await harness.SetEnabledAsync(true);
            // A state wait (not a timing): the backlog is rendered once the worker runs again — at most 30 s.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (store.PrerendersPending > 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
            var afterOn = Variants(workDir).Except(before).Select(file => Path.GetFileName(file)).ToList();

            using (new AssertionScope($"turned off with {pendingWhileOff} width(s) queued, then on"))
            {
                whileOff.Should().BeEmpty("nothing is written while the media server is off");
                pendingWhileOff.Should().BeGreaterThan(0, "the 500 width was still queued behind the held render when it was turned off");
                store.PrerendersPending.Should().Be(0, "the queued backlog is rendered once the media server is on again");
                afterOn.Should().Contain("500.webp", "the width queued before the turn-off is rendered after the turn-on");
            }
        }
        finally
        {
            release.Set();
            await harness.DisposeAsync();
        }
    }

    /// <summary> Every variant file under the work dir. </summary>
    private static HashSet<string> Variants(string workDir)
    {
        var marker = $"{Path.DirectorySeparatorChar}variants{Path.DirectorySeparatorChar}";
        return Directory.Exists(workDir)
            ? Directory.EnumerateFiles(workDir, "*.webp", SearchOption.AllDirectories).Where(file => file.Contains(marker, StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal)
            : [];
    }
}
