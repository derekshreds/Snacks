using System.Diagnostics;
using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.Services;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Process priorities: batch encodes run at nice +10 (Windows <c>BelowNormal</c>) while playback is
///     active — only with the media server on — and are restored when it ends. Only where the system lets a
///     lowered priority be restored (Unix needs a privilege for that); elsewhere nothing is lowered. Playback ffmpeg asks for
///     <c>AboveNormal</c> only on Windows.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class BatchPriorityTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    private static Process Sleeper()
    {
        var start = new ProcessStartInfo("/bin/sleep") { UseShellExecute = false };
        start.ArgumentList.Add("30");
        return Process.Start(start)!;
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(); process.WaitForExit(5000); } catch { /* gone */ }
        process.Dispose();
    }

    private static bool Privileged => !OperatingSystem.IsWindows() && Environment.UserName == "root";

    /// <summary> This test process's nice value: a child inherits it (a shell's background job runs at +5). </summary>
    private static string BaseNice => BatchPriorityHookTests.Nice(Environment.ProcessId) ?? "0";

    /// <summary> What +10 makes of <see cref="BaseNice"/> (capped at 19). </summary>
    private static string LoweredNice => Math.Min(19, int.Parse(BaseNice, System.Globalization.CultureInfo.InvariantCulture) + UnixPriorityApplier.NiceIncrement)
        .ToString(System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void A_batch_process_runs_lowered_only_while_playback_is_active_and_only_with_the_module_on()
    {
        if (OperatingSystem.IsWindows()) return;
        var on = true;
        // An applier told it can restore (as root with CAP_SYS_NICE would): the lowering itself, and what happens when the
        // system still refuses a restore. Where restoring is impossible nothing is lowered at all (the test below).
        var controller = new BatchPriorityController(new UnixPriorityApplier(canRestore: true), () => on);
        var batch = Sleeper();
        try
        {
            using var scope = controller.Track(batch);
            BatchPriorityHookTests.Nice(batch.Id).Should().Be(BaseNice, "nothing plays yet");
            controller.SetActive(true);
            BatchPriorityHookTests.Nice(batch.Id).Should().Be(LoweredNice);
            controller.Lowered.Should().Equal(batch.Id);

            controller.SetActive(false);
            if (Privileged)
            {
                BatchPriorityHookTests.Nice(batch.Id).Should().Be(BaseNice);
                controller.Lowered.Should().BeEmpty();
            }
            else
            {
                BatchPriorityHookTests.Nice(batch.Id).Should().Be(LoweredNice, "raising a priority again needs a privilege here: the encode finishes lowered");
                controller.RestoreRefused.Should().Equal(batch.Id);
            }
            controller.SetActive(true);                                  // a refused process is not touched again
        }
        finally { Kill(batch); }
        controller.Lowered.Should().BeEmpty("a finished batch process is forgotten");

        // A batch encode started while playback runs is lowered at once; with the module off nothing is ever touched.
        var late = Sleeper();
        try
        {
            using (controller.Track(late)) BatchPriorityHookTests.Nice(late.Id).Should().Be(LoweredNice);
        }
        finally { Kill(late); }
        on = false;
        var off = new BatchPriorityController(new UnixPriorityApplier(canRestore: true), () => on);
        off.SetActive(true);
        var untouched = Sleeper();
        try
        {
            using (off.Track(untouched))
            {
                BatchPriorityHookTests.Nice(untouched.Id).Should().Be(BaseNice, "the media server is off");
                off.Lowered.Should().BeEmpty();
                // A batch encode started while the media server was off is never tracked: turning it on and playing later
                // leaves that encode alone (only encodes started while it is on are ever touched).
                on = true;
                off.SetActive(false);
                off.SetActive(true);
                BatchPriorityHookTests.Nice(untouched.Id).Should().Be(BaseNice);
            }
        }
        finally { Kill(untouched); }
    }

    [Fact]
    public void Windows_runs_batch_encodes_below_normal_and_restores_the_class_they_had()
    {
        // The class is read before lowering and restored exactly — a batch encode that inherited AboveNormal comes back to
        // AboveNormal, one already BelowNormal (Task Scheduler's default) or Idle is never touched (restoring it to Normal
        // would put it above where it runs with the module off).
        using var process = Process.GetCurrentProcess();
        var cases = new (ProcessPriorityClass Start, ProcessPriorityClass[] Calls)[]
        {
            (ProcessPriorityClass.Normal,      [ProcessPriorityClass.BelowNormal, ProcessPriorityClass.Normal]),
            (ProcessPriorityClass.AboveNormal, [ProcessPriorityClass.BelowNormal, ProcessPriorityClass.AboveNormal]),
            (ProcessPriorityClass.BelowNormal, []),
            (ProcessPriorityClass.Idle,        []),
        };
        foreach (var (start, expected) in cases)
        {
            var current = start;
            var calls = new List<ProcessPriorityClass>();
            var applier = new WindowsPriorityApplier(_ => current, (_, value) => { calls.Add(value); current = value; });
            applier.CanRestore.Should().BeTrue();
            var controller = new BatchPriorityController(applier);
            using (controller.Track(process))
            {
                controller.SetActive(true);
                controller.SetActive(false);
            }
            calls.Should().Equal(expected, $"a batch encode at {start}");
            current.Should().Be(start, "it ends where it was");
            controller.RestoreRefused.Should().BeEmpty("Windows needs no privilege to restore");
        }
        new LocalChunkExecutorOptions().Priority.Should().Be(OperatingSystem.IsWindows() ? ProcessPriorityClass.AboveNormal : null,
            "playback ffmpeg asks for AboveNormal only where that needs no privilege");
    }

    [Fact]
    public void Where_a_lowered_batch_encode_cannot_be_restored_nothing_is_lowered()
    {
        // Measured on macOS: a batch encode lowered during playback would stay at nice 10 after it ended, also with the
        // module off — setpriority back to 0 is EACCES unprivileged. The applier probes once whether it
        // could restore; where it could not, batch priorities are left as they are, before, during and after playback.
        if (OperatingSystem.IsWindows()) return;
        new UnixPriorityApplier().CanRestore.Should().Be(UnixPriorityApplier.ProbeCanRestore());
        if (OperatingSystem.IsMacOS()) UnixPriorityApplier.ProbeCanRestore().Should().Be(Privileged, "macOS lets only root lower a nice value again");
        var on = true;
        var controller = new BatchPriorityController(new UnixPriorityApplier(canRestore: false), () => on);
        var batch = Sleeper();
        try
        {
            using var scope = controller.Track(batch);
            controller.SetActive(true);
            BatchPriorityHookTests.Nice(batch.Id).Should().Be(BaseNice, "it could not be restored, so it is not lowered");
            controller.Lowered.Should().BeEmpty();
            controller.PlaybackActive.Should().BeTrue();
            var late = Sleeper();
            try
            {
                using (controller.Track(late)) BatchPriorityHookTests.Nice(late.Id).Should().Be(BaseNice, "nor is one started during playback");
            }
            finally { Kill(late); }
            controller.SetActive(false);
            on = false;
            BatchPriorityHookTests.Nice(batch.Id).Should().Be(BaseNice, "playback ended and the module is off: nothing is left lowered");
            controller.RestoreRefused.Should().BeEmpty();
        }
        finally { Kill(batch); }
    }

    [Fact]
    public void An_exited_batch_process_is_never_touched()
    {
        // The transcoder disposes its scope after the child was reaped; acting on the bare id then could
        // renice whatever process reuses it. The applier holds the Process and skips an exited one.
        if (OperatingSystem.IsWindows()) return;
        var dead = Sleeper();
        dead.Kill();
        dead.WaitForExit(5000);
        new UnixPriorityApplier(canRestore: true).Lower(dead).Should().BeNull("an exited process is never reniced");
        new UnixPriorityApplier(canRestore: true).Restore(dead, 0).Should().BeFalse();
        dead.Dispose();
    }

    [Fact]
    public async Task While_playback_is_off_the_hook_builds_no_playback_engine_and_starting_the_media_server_builds_it_first()
    {
        // The transcoder resolves its batch-priority hook at construction. With the module registered that must not build the
        // controller and the whole playback engine on every install: nothing is built until playback is possible.
        var engines = 0;
        using var ctx = new MediaServerTestContext(services => services.AddSingleton(sp =>
        {
            Interlocked.Increment(ref engines);
            return ActivatorUtilities.CreateInstance<PlaybackEngine>(sp);
        }));
        var hook = ctx.Services.GetRequiredService<IBatchProcessPriority>();
        var adapter = hook.Should().BeOfType<LazyBatchPriority>().Subject;
        await ctx.Feature.InitializeAsync();

        using var self = Process.GetCurrentProcess();
        hook.Track(self).Should().BeSameAs(NullBatchProcessPriority.Instance.Track(self), "batch encodes keep their priority");
        adapter.Controller.Should().BeNull();
        Volatile.Read(ref engines).Should().Be(0, "a transcoder-only install never constructs the playback engine");

        // The controller exists once the media server starts — before it is on, so before any session can open — and so it
        // sees every ActiveChanged.
        var atStarting = (BatchPriorityController?)null;
        ctx.Feature.StateChanged += (_, e) => { if (e.Current == Snacks.MediaServer.MediaServerState.Starting) atStarting = adapter.Controller; };
        await ctx.SetEnabledAsync(true);
        ctx.Feature.IsEnabled.Should().BeTrue();
        atStarting.Should().NotBeNull().And.BeSameAs(ctx.Services.GetRequiredService<BatchPriorityController>());
        Volatile.Read(ref engines).Should().Be(1);

        await ctx.SetEnabledAsync(false);
        adapter.Controller.Should().BeSameAs(atStarting, "once built it stays (it restores lowered encodes when playback ends)");
    }

    [FfmpegFact]
    public async Task Playback_sessions_lower_tracked_batch_encodes_through_the_engine_and_restore_them_when_they_end()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var h = await SessionHarness.StartAsync();
        var hook = h.Services.GetRequiredService<IBatchProcessPriority>();
        hook.Should().BeOfType<LazyBatchPriority>("the media server replaces the transcoder's no-op");
        var controller = ((LazyBatchPriority)hook).Controller!;
        controller.Should().NotBeNull("the media server is on: its controller was built when it started");
        var batch = Sleeper();
        var restorable = UnixPriorityApplier.ProbeCanRestore();
        try
        {
            using var scope = hook.Track(batch);
            BatchPriorityHookTests.Nice(batch.Id).Should().Be(BaseNice);
            controller.PlaybackActive.Should().BeFalse();
            var movie = h.Movie();
            await h.UseMediaAsync(movie, media.Get("engine.mkv"));
            var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
            controller.PlaybackActive.Should().BeTrue("a stream set is open: playback is active");
            BatchPriorityHookTests.Nice(batch.Id).Should().Be(restorable ? LoweredNice : BaseNice,
                restorable ? "lowered while playback is active" : "this system could not restore it, so it is not lowered");
            (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, "/api/media/v1/playback/sessions/" + session["sessionId"]!.GetValue<string>()))
                .StatusCode.Should().Be(HttpStatusCode.NoContent);
            await EngineTestSupport.WaitUntilAsync(() => !controller.PlaybackActive, "playback ended");
            controller.Lowered.Should().BeEmpty();
            BatchPriorityHookTests.Nice(batch.Id).Should().Be(BaseNice, "nothing is left lowered after playback");
        }
        finally { Kill(batch); }
    }
}
