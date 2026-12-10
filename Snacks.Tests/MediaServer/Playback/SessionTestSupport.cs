using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.Services;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Browse;

namespace Snacks.Tests.MediaServer.Playback;

/******************************************************************
 *  Playback session test support. Classes using it join
 *  [Collection("EnvConfigOverrides")]. Synthetic names; generated
 *  lavfi media; nothing from a real library.
 ******************************************************************/

/// <summary>
///     A clock whose time and timers move only when the test advances it — registered as the app's
///     <see cref="TimeProvider"/> in one harness, so a grace period is asserted by its expiry, never by the wall clock. It starts at
///     the current second; timers due by the new time fire on the thread pool.
/// </summary>
internal sealed class TimerClock : TimeProvider
{
    private readonly object _sync = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);

    /// <inheritdoc/>
    public override DateTimeOffset GetUtcNow()
    {
        lock (_sync) return _now;
    }

    /// <inheritdoc/>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary> Timers started with <paramref name="dueTime"/> that are waiting (created, not fired, not stopped). </summary>
    /// <param name="dueTime"> The due time they were started with. </param>
    public int Waiting(TimeSpan dueTime)
    {
        lock (_sync) return _timers.Count(t => t.Requested == dueTime);
    }

    /// <summary> Moves the time on by <paramref name="by"/> and fires every timer due by then (a periodic one once). </summary>
    /// <param name="by"> How far. </param>
    public void Advance(TimeSpan by)
    {
        List<ManualTimer> due;
        lock (_sync)
        {
            _now += by;
            due = _timers.Where(t => t.Due <= _now).ToList();
            foreach (var timer in due)
            {
                if (timer.Period is { } period) timer.Due = _now + period;
                else _timers.Remove(timer);
            }
        }
        foreach (var timer in due) ThreadPool.QueueUserWorkItem(static t => t.Fire(), timer, preferLocal: false);
    }

    private sealed class ManualTimer(TimerClock clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset Due { get; set; }

        public TimeSpan Requested { get; private set; }

        public TimeSpan? Period { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._sync)
            {
                clock._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                Requested = dueTime;
                Due       = clock._now + dueTime;
                Period    = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? null : period;
                clock._timers.Add(this);
            }
            return true;
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (clock._sync) clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
///     A <see cref="BrowseHarness"/> (Kestrel loopback, media server on, manual clock, three profiles) whose items can be
///     pointed at generated clips with real probed facts, plus a database command counter (hot paths must not query) and
///     session tunables suited to tests (the sweeper is run by hand).
/// </summary>
internal sealed class SessionHarness : IAsyncDisposable
{
    private readonly HttpClient _player;

    private SessionHarness(BrowseHarness browse, CommandCounter commands)
    {
        Browse   = browse;
        Commands = commands;
        _player  = new HttpClient { BaseAddress = browse.Accounts.Host.Client.BaseAddress, Timeout = TimeSpan.FromSeconds(60) };
    }

    public BrowseHarness Browse { get; }

    /// <summary> Every SQL command mediaserver.db ran (reset before a hot-path check). </summary>
    public CommandCounter Commands { get; }

    public IServiceProvider Services => Browse.Services;

    public PlaybackSessionManager Sessions => Services.GetRequiredService<PlaybackSessionManager>();

    public PlaybackEngine Engine => Services.GetRequiredService<PlaybackEngine>();

    public ManualClock Clock => Browse.Accounts.Clock;

    public static async Task<SessionHarness> StartAsync(PlaybackSessionOptions? options = null, Action<IServiceCollection>? services = null)
    {
        var commands = new CommandCounter { Enabled = true };
        var browse = await BrowseHarness.StartAsync(new SyntheticCatalogSpec(Movies: 12, Shows: 2, SeasonsPerShow: 1, EpisodesPerSeason: 3, Albums: 2, TracksPerAlbum: 2),
            collection =>
            {
                collection.ConfigureDbContext<MediaServerDbContext>(o => o.AddInterceptors(commands));
                // The harness's own options follow the settings' lease as the module's do (a test's own are kept as given).
                if (options != null) collection.AddSingleton(options);
                else collection.AddSingleton(sp => Snacks.MediaServer.MediaServerTuning.Bind(
                    new PlaybackSessionOptions { SweepInterval = TimeSpan.FromHours(1), ReplacedRenditionGrace = TimeSpan.FromMilliseconds(300) },
                    sp.GetService<Snacks.MediaServer.MediaServerSettingsStore>()));
                // Motion previews and resume frames are background work of their own (ffmpeg, artwork, database writes) that
                // would run into other tests' counting windows and state comparisons; the tests about them turn them on.
                collection.AddSingleton(new Snacks.MediaServer.Playback.Extras.PreviewOptions { Disabled = true });
                collection.AddSingleton(new Snacks.MediaServer.Playback.Extras.ResumeFrameOptions { Disabled = true });
                services?.Invoke(collection);
            });
        // (BrowseHarness.StartAsync already waited for the background media-job service.)
        return new SessionHarness(browse, commands);
    }

    /// <summary> An available movie (not in the kids library), for tests that need any title. </summary>
    public int Movie(int skip = 0)
        => Browse.Catalog.OfType(CatalogItemType.Movie).Where(m => m.Available && m.RatingRank is 0 or 8).Skip(skip).First().Id;

    /// <summary>
    ///     Points <paramref name="itemId"/>'s file at <paramref name="path"/> with its real probed facts (codecs, streams,
    ///     chapters, start time …), size and mtime, and sets the item's duration to the clip's.
    /// </summary>
    public async Task<int> UseMediaAsync(int itemId, string path, Action<LibraryFile>? adjust = null)
    {
        var kind  = path.EndsWith(".m4a", StringComparison.Ordinal) || path.EndsWith(".wma", StringComparison.Ordinal) || path.EndsWith(".mka", StringComparison.Ordinal)
                    || path.EndsWith(".flac", StringComparison.Ordinal) ? LibraryFileKind.Audio : LibraryFileKind.Video;
        var probe = await new FfprobeMediaProbe(new FfprobeService()).ProbeAsync(path, kind, CancellationToken.None);
        probe.Facts.Should().NotBeNull(probe.Error);
        var fileId = Browse.Catalog.FileOf[itemId];
        await using var db = Browse.Db();
        var file = await db.LibraryFiles.SingleAsync(f => f.Id == fileId);
        probe.Facts!.ApplyTo(file);
        var info = new FileInfo(path);
        file.Path        = path;
        file.Directory   = Path.GetDirectoryName(path)!;
        file.FileName    = Path.GetFileName(path);
        file.Size        = info.Length;
        file.Mtime       = info.LastWriteTimeUtc.Ticks;
        file.Kind        = kind;
        file.MissingSince = null;
        adjust?.Invoke(file);
        await db.SaveChangesAsync();
        await db.CatalogItems.Where(i => i.Id == itemId).ExecuteUpdateAsync(s => s.SetProperty(i => i.DurationSeconds, file.DurationSeconds));
        return fileId;
    }

    /// <summary>
    ///     Adds another version of <paramref name="itemId"/>: a file at <paramref name="path"/> with its real probed facts,
    ///     linked to the item and in the same libraries as the item's first file. Returns its id.
    /// </summary>
    public async Task<int> AddVersionAsync(int itemId, string path)
    {
        var probe = await new FfprobeMediaProbe(new FfprobeService()).ProbeAsync(path, LibraryFileKind.Video, CancellationToken.None);
        probe.Facts.Should().NotBeNull(probe.Error);
        var info = new FileInfo(path);
        var file = new LibraryFile
        {
            Path = path, PathKey = path, Directory = Path.GetDirectoryName(path)!, FileName = Path.GetFileName(path),
            Kind = LibraryFileKind.Video, AddedAt = DateTime.UtcNow,
        };
        probe.Facts!.ApplyTo(file);
        file.Size  = info.Length;
        file.Mtime = info.LastWriteTimeUtc.Ticks;
        await using var db = Browse.Db();
        db.LibraryFiles.Add(file);
        await db.SaveChangesAsync();
        var first = Browse.Catalog.FileOf[itemId];
        db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = itemId, LibraryFileId = file.Id });
        foreach (var library in await db.LibraryFileMembers.Where(m => m.LibraryFileId == first).Select(m => m.LibraryId).ToListAsync())
            db.LibraryFileMembers.Add(new LibraryFileMember { LibraryId = library, LibraryFileId = file.Id });
        await db.SaveChangesAsync();
        return file.Id;
    }

    public async Task<HttpResponseMessage> SendAsync(BrowseHarness.Profile? profile, HttpMethod method, string path, object? body = null, string? range = null,
                                                     CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(method, path.StartsWith('/') ? path : "/api/media/v1/" + path);
        if (profile != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.AccessToken);
        if (range != null) request.Headers.TryAddWithoutValidation("Range", range);
        if (body != null) request.Content = JsonContent.Create(body);
        var response = await _player.SendAsync(request, cancellationToken);
        await response.Content.LoadIntoBufferAsync(cancellationToken);
        return response;
    }

    public async Task<JsonObject> CreateAsync(BrowseHarness.Profile profile, object body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await SendAsync(profile, HttpMethod.Post, "playback/sessions", body);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    public async Task<string> TextAsync(BrowseHarness.Profile profile, string url)
    {
        var response = await SendAsync(profile, HttpMethod.Get, url);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"GET {url}: {text}");
        return text;
    }

    /// <summary>
    ///     GETs a file that must arrive (an init, a segment, a range), as a player does: a <c>503 capacity</c> answer is asked again
    ///     after its <c>Retry-After</c> until <see cref="CapacityRetryBudget"/>. A request the
    ///     session needs now is answered within 6 s (<c>NeedNowHoldBound</c>) — <c>200</c> or that <c>503</c> — so on a slow host
    ///     (Linux CI: libx264 on 2 CPUs under load) a first encode longer than the bound is waited for by retrying, not inside one
    ///     request. Every other status fails at once. Tests about the capacity answers themselves read them
    ///     through <see cref="SendAsync"/>.
    /// </summary>
    /// <remarks>
    ///     Every retried <c>503</c> is recorded (<see cref="CapacityRetryLog"/>: route, reason, Retry-After,
    ///     estimate), and every call states which ones it allows (its <paramref name="allowed"/> argument, no default):
    ///     <see cref="Retried503.None"/> where no <c>503</c> can come (a cached file, a stored file); <see cref="Retried503.Preparing"/> where a producer
    ///     may still be making the file on a slow host: then each one must be <c>preparing</c> (its producer runs and makes it),
    ///     never <c>busy</c> or <c>no_encoder</c>. A <c>503</c> the test does not allow fails at once with its body (a blanket
    ///     retry would hide product <c>503</c>s, such as a <c>busy</c> at 6 s on a slow host).
    /// </remarks>
    public async Task<byte[]> BytesAsync(BrowseHarness.Profile profile, string url, Retried503 allowed)
    {
        var allow = allowed;
        var until = DateTime.UtcNow + CapacityRetryBudget;
        while (true)
        {
            var response = await SendAsync(profile, HttpMethod.Get, url);
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable && DateTime.UtcNow < until)
            {
                var body = await response.Content.ReadAsStringAsync();
                if (body.Contains("\"capacity\"", StringComparison.Ordinal))
                {
                    string? reason = null;
                    int? readyIn = null;
                    try
                    {
                        var json = JsonNode.Parse(body);
                        reason  = json?["reason"]?.GetValue<string>();
                        readyIn = json?["readyInSeconds"]?.GetValue<int>();
                    }
                    catch (System.Text.Json.JsonException) { /* recorded without a reason */ }
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1);
                    lock (_retries) _retries.Add(new CapacityRetry(url, reason, wait, readyIn));
                    Interlocked.Increment(ref _capacityRetries);
                    (allow == Retried503.Preparing && reason == "preparing").Should().BeTrue(
                        $"GET {url} answered 503 capacity, which this test allows only as {allow} (a running producer making it answers preparing): {body}");
                    await Task.Delay(wait < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : wait > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : wait);
                    continue;
                }
                response.StatusCode.Should().Be(HttpStatusCode.OK, $"GET {url}: {body}");
            }
            response.StatusCode.Should().Be(HttpStatusCode.OK, $"GET {url}: {await response.Content.ReadAsStringAsync()}");
            return await response.Content.ReadAsByteArrayAsync();
        }
    }

    /// <summary> How long <see cref="BytesAsync"/> keeps asking again after <c>503 capacity</c> answers. </summary>
    public static readonly TimeSpan CapacityRetryBudget = TimeSpan.FromSeconds(120);

    private int _capacityRetries;
    private readonly List<CapacityRetry> _retries = [];

    /// <summary> <c>503 capacity</c> answers <see cref="BytesAsync"/> asked again after (0 on a host that encodes within the bound). </summary>
    public int CapacityRetries => Volatile.Read(ref _capacityRetries);

    /// <summary> Every <c>503 capacity</c> <see cref="BytesAsync"/> retried — route, reason, Retry-After, estimate. </summary>
    public IReadOnlyList<CapacityRetry> CapacityRetryLog
    {
        get { lock (_retries) return _retries.ToList(); }
    }

    public async ValueTask DisposeAsync()
    {
        _player.Dispose();
        await Browse.DisposeAsync();
    }
}

/// <summary> The <c>503 capacity</c> answers a <see cref="SessionHarness.BytesAsync"/> read may retry. </summary>
internal enum Retried503
{
    /// <summary> None: the file is there (cached, a Direct Play range) or nothing may make the client wait. </summary>
    None,

    /// <summary> Only <c>preparing</c>: a producer runs and makes the file (a slow host's first encode); never <c>busy</c>/<c>no_encoder</c>. </summary>
    Preparing,
}

/// <summary> One <c>503 capacity</c> a <see cref="SessionHarness.BytesAsync"/> read retried. </summary>
/// <param name="Url"> The route. </param>
/// <param name="Reason"> Its <c>reason</c> (null: a production failure). </param>
/// <param name="RetryAfter"> Its <c>Retry-After</c>. </param>
/// <param name="ReadyInSeconds"> Its estimate, when it had one. </param>
internal sealed record CapacityRetry(string Url, string? Reason, TimeSpan RetryAfter, int? ReadyInSeconds);

/// <summary> Device profiles as the real player sends them. </summary>
internal static class Profiles
{
    /// <summary> Electron 43 on an SDR display (MKV direct-plays through &lt;video src&gt;). </summary>
    public static object Electron => new
    {
        directPlay = new { containers = new[] { "mp4", "mov", "matroska", "webm" }, videoCodecs = new[] { "h264", "hevc", "av1", "vp9" }, audioCodecs = new[] { "aac", "mp3", "opus", "flac" } },
        mse = new { videoCodecs = new object[] { new { codec = "h264", maxLevel = 52 }, new { codec = "hevc", maxBitDepth = 10 } }, audioCodecs = new[] { "aac", "mp3", "opus", "flac" } },
        hdr = Array.Empty<string>(), maxWidth = 3840, maxHeight = 2160, maxAudioChannels = 2, audioTrackSwitching = true,
    };

    /// <summary>
    ///     The TV app (ExoPlayer, players/android DeviceProfileBuilder): its own decoders and passthrough, AC-3 among them
    ///     (<c>exactCodecs</c>), and any audio track of a file it plays directly.
    /// </summary>
    public static object Tv => new
    {
        directPlay = new { containers = new[] { "mp4", "mov", "matroska", "webm" }, videoCodecs = new[] { "h264", "hevc" }, audioCodecs = new[] { "aac", "ac3", "eac3" } },
        mse = new { videoCodecs = new object[] { new { codec = "h264", maxLevel = 52 }, new { codec = "hevc", maxBitDepth = 10 } }, audioCodecs = new[] { "aac", "ac3", "eac3" } },
        hdr = Array.Empty<string>(), maxWidth = 3840, maxHeight = 2160, maxAudioChannels = 6, audioTrackSwitching = true, exactCodecs = true,
    };

    /// <summary> No Direct Play (a client whose &lt;video src&gt; failed): H.264/HEVC copy into HLS. </summary>
    public static object MseOnly => new
    {
        directPlay = new { containers = Array.Empty<string>(), videoCodecs = Array.Empty<string>(), audioCodecs = Array.Empty<string>() },
        mse = new { videoCodecs = new object[] { new { codec = "h264", maxLevel = 52 }, new { codec = "hevc", maxBitDepth = 10 } }, audioCodecs = new[] { "aac" } },
        hdr = Array.Empty<string>(), maxWidth = 1920, maxHeight = 1080, maxAudioChannels = 2, audioTrackSwitching = true,
    };

    /// <summary> A device that can neither direct-play nor take a copied H.264 stream: everything is transcoded. </summary>
    public static object TranscodeOnly => new
    {
        directPlay = new { containers = Array.Empty<string>(), videoCodecs = Array.Empty<string>(), audioCodecs = Array.Empty<string>() },
        mse = new { videoCodecs = new object[] { new { codec = "vp9", maxBitDepth = 8 } }, audioCodecs = new[] { "aac" } },
        hdr = Array.Empty<string>(), maxWidth = 1920, maxHeight = 1080, maxAudioChannels = 2, audioTrackSwitching = true,
    };
}
