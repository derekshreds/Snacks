using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Playback.Extras;
using Snacks.Tests.MediaServer.Accounts;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/******************************************************************
 *  Browse/state test support. Classes using BrowseHarness join
 *  [Collection("EnvConfigOverrides")] (it sets SNACKS_WORK_DIR).
 *  Every name is synthetic ("Movie 00042", "kid-profile").
 ******************************************************************/

/// <summary> Counts (and keeps) every SQL statement a context runs. </summary>
internal sealed class CommandCounter : DbCommandInterceptor
{
    private readonly List<string> _commands = new();

    public bool Enabled { get; set; } = true;

    public int Count
    {
        get { lock (_commands) return _commands.Count; }
    }

    public IReadOnlyList<string> Commands
    {
        get { lock (_commands) return _commands.ToList(); }
    }

    public void Reset()
    {
        lock (_commands) _commands.Clear();
    }

    private void Record(DbCommand command)
    {
        if (!Enabled) return;
        lock (_commands) _commands.Add(command.CommandText);
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
                                                                                      InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
                                                                               CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
                                                                              CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }
}

/// <summary> The three synthetic viewing policies the browse tests compare. </summary>
internal static class TestPolicies
{
    /// <summary> No limit. </summary>
    public static PlayerViewerPolicy Adult => PlayerViewerPolicy.Unrestricted;

    /// <summary> PG movies, TV-Y7 shows, no unrated titles. </summary>
    public static PlayerViewerPolicy Kid => new(8, 7, false, true, []);

    /// <summary> Only the Kids library (any rating). </summary>
    public static PlayerViewerPolicy KidsLibrary(int kidsLibraryId) => new(null, null, true, false, [kidsLibraryId]);

    /// <summary> An access principal for <paramref name="userId"/> with <paramref name="policy"/>. </summary>
    public static PlayerPrincipal Principal(int userId, PlayerViewerPolicy policy) => new()
    {
        AuthClass = PlayerAuthClass.Access, UserId = userId, DeviceId = 0, AccessTokenId = 0, Policy = policy,
    };
}

/// <summary>
///     A migrated temp database with a synthetic catalog, three player rows (ids 1–3) and a statement counter — for
///     service-level tests of the browse queries (no HTTP).
/// </summary>
internal sealed class BrowseDatabase : IDisposable
{
    private BrowseDatabase(TempMediaDatabase database, CommandCounter counter, SyntheticCatalog catalog)
    {
        Database = database;
        Counter  = counter;
        Catalog  = catalog;
    }

    public TempMediaDatabase Database { get; }

    public CommandCounter Counter { get; }

    public SyntheticCatalog Catalog { get; }

    public static async Task<BrowseDatabase> CreateAsync(SyntheticCatalogSpec spec)
    {
        var counter  = new CommandCounter { Enabled = false };
        var database = new TempMediaDatabase(counter);
        await using var db = database.CreateContext();
        var catalog = await SyntheticCatalog.SeedAsync(db, spec);
        for (var id = 1; id <= 3; id++)
            db.PlayerUsers.Add(new PlayerUser { Id = id, Username = $"user{id}", DisplayName = $"User {id}", PasswordHash = "x", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        counter.Enabled = true;
        return new BrowseDatabase(database, counter, catalog);
    }

    public MediaServerDbContext Context() => Database.CreateContext();

    public void Dispose() => Database.Dispose();
}

/// <summary>
///     A Kestrel host (<see cref="AccountsHarness"/>) with a synthetic catalog in its database and three signed-in profiles:
///     <see cref="Adult"/> (no limits), <see cref="Kid"/> (PG / TV-Y7, no unrated) and <see cref="Library"/> (Kids library
///     only). Player calls go through <see cref="GetAsync"/> / <see cref="SendAsync"/> with a profile's access token.
/// </summary>
internal sealed class BrowseHarness : IAsyncDisposable
{
    private readonly HttpClient _player;

    private BrowseHarness(AccountsHarness accounts, SyntheticCatalog catalog)
    {
        Accounts = accounts;
        Catalog  = catalog;
        // Player calls never carry the control-panel API key.
        _player  = new HttpClient { BaseAddress = accounts.Host.Client.BaseAddress };
    }

    public AccountsHarness Accounts { get; }

    public SyntheticCatalog Catalog { get; }

    public Profile Adult { get; private set; } = null!;

    public Profile Kid { get; private set; } = null!;

    public Profile Library { get; private set; } = null!;

    public IServiceProvider Services => Accounts.Services;

    /// <summary>
    ///     Waits until a media-server worker runs — and fails at once with the worker's own exception when its run threw
    ///     (<see cref="Snacks.MediaServer.MediaServerBackgroundService.LastFailure"/>), instead of waiting out the timeout and reporting
    ///     no cause.
    /// </summary>
    internal static async Task WaitForWorkerAsync(Func<bool> running, Func<Exception?> failure, string name, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!running())
        {
            if (failure() is { } failed) throw new InvalidOperationException($"{name} failed to start: {failed.GetType().Name}: {failed.Message}", failed);
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting until {name} runs (it reported no failure)");
            await Task.Delay(10);
        }
    }

    public static async Task<BrowseHarness> StartAsync(SyntheticCatalogSpec? spec = null, Action<IServiceCollection>? services = null)
    {
        var accounts = await AccountsHarness.StartAsync(services: services);
        // The background media-job service starts with the module, off the host's own start (a few statements of
        // its own). Wait for it before seeding and before any test request: /home lists previews, and detail opens queue sets, only
        // while it runs, and the seeding then never overlaps its start.
        var jobs = accounts.Services.GetService<Snacks.MediaServer.Playback.Extras.MediaJobService>();
        if (jobs != null && accounts.Services.GetRequiredService<Snacks.MediaServer.MediaServerFeature>().IsEnabled)
        {
            try
            {
                await WaitForWorkerAsync(() => jobs.IsRunning, () => jobs.LastFailure, "the background media-job service", TimeSpan.FromSeconds(30));
            }
            catch
            {
                await accounts.DisposeAsync();
                throw;
            }
        }
        SyntheticCatalog catalog;
        await using (var db = await accounts.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>().CreateDbContextAsync())
            catalog = await SyntheticCatalog.SeedAsync(db, spec ?? new SyntheticCatalogSpec());
        accounts.Services.GetRequiredService<CatalogRevision>().Bump();

        var harness = new BrowseHarness(accounts, catalog);
        await accounts.EnableAdminAuthAsync();
        harness.Adult   = await harness.CreateAsync("adult-profile", new { });
        harness.Kid     = await harness.CreateAsync("kid-profile", new { maxMovieRank = 8, maxTvRank = 7, allowUnrated = false });
        harness.Library = await harness.CreateAsync("library-profile", new { allLibraries = false, libraryIds = new[] { catalog.KidsLibraryId } });
        return harness;
    }

    private async Task<Profile> CreateAsync(string username, object restrictions)
    {
        var player = await Accounts.CreatePlayerAsync(username, restrictions);
        var login  = await Accounts.LoginAsync(username);
        return new Profile(player["id"]!.GetValue<int>(), login.AccessToken!, login.RefreshToken);
    }

    public MediaServerDbContext Db() => Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>().CreateDbContext();

    /// <summary> A GET with the profile's token (and optional <c>If-None-Match</c>). </summary>
    public async Task<HttpResponseMessage> GetAsync(Profile profile, string path, string? ifNoneMatch = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/media/v1/" + path.TrimStart('/'));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.AccessToken);
        if (ifNoneMatch != null) request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        var response = await _player.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    /// <summary>
    ///     Polls <paramref name="path"/> with <c>If-None-Match: </c><paramref name="etag"/> until it answers 200 (fails
    ///     after <paramref name="timeout"/>, default 30 s) and returns that response. A background job saves its asset Ready first
    ///     and moves <c>/home</c>'s revision only after its ready hook ran (so a page that reads the new revision also finds the
    ///     asset in memory): a GET between the two is a correct 304, so a test waits for the move itself, never for the row.
    /// </summary>
    public async Task<HttpResponseMessage> WaitForChangeAsync(Profile profile, string path, string etag, string because, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (true)
        {
            var response = await GetAsync(profile, path, etag);
            if (response.StatusCode != HttpStatusCode.NotModified) return response;
            response.Dispose();
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"GET {path} still answered 304 to {etag}: expected {because}");
            await Task.Delay(20);
        }
    }

    /// <summary>
    ///     Follows <paramref name="path"/>'s ETag from <paramref name="etag"/> until a page satisfies
    ///     <paramref name="carries"/>, and returns that page: every <c>200</c> that does not yet carries its ETag on as the next
    ///     <c>If-None-Match</c> — another background job (a Continue card's trickplay set, a resume frame) may move the revision
    ///     before the change the test waits for, and <see cref="WaitForChangeAsync"/> returned at that first move, with a page made
    ///     before the awaited change. A <c>304</c> to an ETag of a page without the change is still waited out: if the change never
    ///     moved the ETag, this fails after <paramref name="timeout"/> (default 30 s).
    /// </summary>
    public async Task<JsonObject> WaitForPageAsync(Profile profile, string path, string etag, Func<JsonObject, bool> carries, string because, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        var moves = 0;
        while (true)
        {
            using (var response = await GetAsync(profile, path, etag))
            {
                if (response.StatusCode != HttpStatusCode.NotModified)
                {
                    var text = await response.Content.ReadAsStringAsync();
                    response.StatusCode.Should().Be(HttpStatusCode.OK, $"GET {path}: {text}");
                    var page = JsonNode.Parse(text)!.AsObject();
                    if (carries(page)) return page;
                    etag = response.Headers.ETag!.Tag;                 // a move that is not the awaited one: wait for the next
                    moves++;
                }
            }
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"GET {path} never carried the change after {moves} other ETag move(s) (last {etag}): expected {because}");
            await Task.Delay(20);
        }
    }

    /// <summary> GET expecting 200; the body as JSON. </summary>
    public async Task<JsonObject> JsonAsync(Profile profile, string path)
    {
        var response = await GetAsync(profile, path);
        var text     = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"GET {path}: {text}");
        return JsonNode.Parse(text)!.AsObject();
    }

    /// <summary> Any method with an optional JSON body. </summary>
    public async Task<HttpResponseMessage> SendAsync(Profile profile, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, "/api/media/v1/" + path.TrimStart('/'));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.AccessToken);
        if (body != null) request.Content = JsonContent.Create(body);
        var response = await _player.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    /// <summary> A mutation expecting 200; the <c>StateChange</c>. </summary>
    public async Task<JsonObject> MutateAsync(Profile profile, HttpMethod method, string path, object? body = null)
    {
        var response = await SendAsync(profile, method, path, body);
        var text     = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"{method} {path}: {text}");
        return JsonNode.Parse(text)!.AsObject();
    }

    public async ValueTask DisposeAsync()
    {
        _player.Dispose();
        await Accounts.DisposeAsync();
    }

    /// <summary> A signed-in profile. </summary>
    internal sealed record Profile(int UserId, string AccessToken, string RefreshToken);
}

/// <summary> Resume-frame asset rows for the Continue-picture tests. </summary>
internal static class ResumeFrameTestData
{
    internal static MediaAsset Frame(int fileId, int itemId, int userId, double position, string key, long size = 1000, long mtime = 0) => new()
    {
        Kind = MediaAssetKind.ResumeFrame, LibraryFileId = fileId, CatalogItemId = itemId, PlayerUserId = userId,
        ContentKey = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key + position + size))),
        FileSize = size, FileMtime = mtime, GeneratorVersion = ResumeFramePlan.GeneratorVersion, State = MediaAssetState.Ready, ParamsJson = "{}",
        RequestedAt = DateTime.UtcNow, ReadyAt = DateTime.UtcNow, ArtworkKey = key, PositionSeconds = position,
    };
}
