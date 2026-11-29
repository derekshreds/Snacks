using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary>
///     <c>/api/media-server/libraries</c> through the real pipeline (Kestrel loopback, AuthMiddleware, MVC, the
///     module's hosted scan/probe workers) with the fake probe: CRUD and validation (envelope errors, overlap
///     warnings), full and targeted scans, the missing-file guard round trip ("scan anyway"), failed-probe
///     retry, delete keeping catalog items and user state, and the disabled gate.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class MediaLibrariesApiTests
{
    private readonly FakeMediaProbe _probe = new();

    [Fact]
    public async Task While_off_the_api_answers_server_disabled_and_the_page_is_not_found()
    {
        using var work = new TempWorkDir();
        await using var host = await StartAsync();

        var api = await host.Client.GetAsync("/api/media-server/libraries");
        api.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Json(api))["error"]!.GetValue<string>().Should().Be("server_disabled");

        var page = await host.Client.GetAsync("/media-server/libraries");
        page.StatusCode.Should().Be(HttpStatusCode.NotFound);
        File.Exists(work.DatabasePath).Should().BeFalse();
    }

    [Fact]
    public async Task Create_scan_list_update_and_delete_round_trip()
    {
        using var work = new TempWorkDir();
        await using var host = await StartAsync();
        await EnableAsync(host);
        var movies = Folder(work, "movies");
        WriteMedia(Path.Combine(movies, "Alpha (2001)", "Alpha (2001).mkv"));
        WriteMedia(Path.Combine(movies, "Beta (2002)", "Beta (2002).mkv"));

        var created = await host.Client.PostAsJsonAsync("/api/media-server/libraries",
            new { name = "  Movies ", kind = "video", folders = new[] { movies + Path.DirectorySeparatorChar }, scanIntervalMinutes = 0 });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await Json(created);
        var library = body["library"]!;
        var id = library["id"]!.GetValue<int>();
        created.Headers.Location!.ToString().Should().Be($"/api/media-server/libraries/{id}");
        library["name"]!.GetValue<string>().Should().Be("Movies");
        library["kind"]!.GetValue<string>().Should().Be("video");
        library["folders"]!.AsArray().Select(f => f!.GetValue<string>()).Should().Equal(movies);
        library["scanIntervalMinutes"]!.GetValue<int>().Should().Be(0);
        library["createdAt"]!.GetValue<string>().Should().EndWith("Z");
        body["warnings"]!.AsArray().Should().BeEmpty();

        var view = await WaitForAsync(host, id, v => v["counts"]!["movies"]!.GetValue<int>() == 2 && Idle(v));
        view["counts"]!["files"]!.GetValue<int>().Should().Be(2);
        view["scan"]!["itemsFound"]!.GetValue<int>().Should().Be(2);
        view["lastScanCompletedAt"]!.GetValue<string>().Should().EndWith("Z");
        view["nextScanAt"].Should().BeNull("manual libraries are never scheduled");
        view["warnings"]!.AsArray().Should().BeEmpty();

        var list = await Json(await host.Client.GetAsync("/api/media-server/libraries"));
        list["items"]!.AsArray().Should().ContainSingle();
        list["defaultScanIntervalMinutes"]!.GetValue<int>().Should().Be(360);

        var updated = await host.Client.PutAsJsonAsync($"/api/media-server/libraries/{id}", new { name = "Films", scanIntervalMinutes = 60 });
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = (await Json(updated))["library"]!;
        after["name"]!.GetValue<string>().Should().Be("Films");
        after["kind"]!.GetValue<string>().Should().Be("video", "an omitted kind keeps the library's");
        after["folders"]!.AsArray().Should().ContainSingle("omitted folders are kept");
        after["nextScanAt"].Should().NotBeNull();

        var kindChange = await host.Client.PutAsJsonAsync($"/api/media-server/libraries/{id}", new { kind = "music" });
        kindChange.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(kindChange))["message"]!.GetValue<string>().Should().Contain("kind");

        var deleted = await host.Client.DeleteAsync($"/api/media-server/libraries/{id}");
        deleted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(deleted))["deleted"]!.GetValue<bool>().Should().BeTrue();

        foreach (var path in new[] { $"/api/media-server/libraries/{id}", $"/api/media-server/libraries/{id}/status" })
        {
            var gone = await host.Client.GetAsync(path);
            gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await Json(gone))["error"]!.GetValue<string>().Should().Be("not_found");
        }
        (await host.Client.DeleteAsync($"/api/media-server/libraries/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Invalid_input_is_a_400_envelope_and_overlapping_folders_are_warnings()
    {
        using var work = new TempWorkDir();
        await using var host = await StartAsync();
        await EnableAsync(host);
        var media = Folder(work, "media");
        var shows = Folder(work, "media/shows");

        var invalid = await host.Client.PostAsJsonAsync("/api/media-server/libraries",
            new { name = "", kind = "video", folders = new[] { "relative/path", Path.Combine(work.Path, "uploads", "missing") }, scanIntervalMinutes = 2 });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await Json(invalid);
        error["error"]!.GetValue<string>().Should().Be("bad_request");
        error["message"]!.GetValue<string>().Should().Contain("Name").And.Contain("absolute").And.Contain("does not exist").And.Contain("Scan interval");

        var badKind = await host.Client.PostAsJsonAsync("/api/media-server/libraries", new { name = "X", kind = "photos", folders = new[] { media } });
        (await Json(badKind))["message"]!.GetValue<string>().Should().Contain("video or music");

        // An unknown kind does not hide the request's other problems: every one is named.
        var everything = await host.Client.PostAsJsonAsync("/api/media-server/libraries", new { name = "", kind = "tv", folders = new[] { "relative", "/etc" } });
        everything.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(everything))["message"]!.GetValue<string>()
            .Should().Contain("video or music").And.Contain("Name").And.Contain("absolute").And.Contain("outside the folders this server may read");

        var noBody = await host.Client.PostAsync("/api/media-server/libraries", new StringContent("null", System.Text.Encoding.UTF8, "application/json"));
        noBody.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(noBody))["error"]!.GetValue<string>().Should().Be("bad_request");

        var notJson = await host.Client.PostAsync("/api/media-server/libraries", new StringContent("name=X", System.Text.Encoding.UTF8, "text/plain"));
        notJson.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await Json(notJson))["error"]!.GetValue<string>().Should().Be(MediaApiErrorCodes.UnsupportedMediaType);

        var first = await host.Client.PostAsJsonAsync("/api/media-server/libraries", new { name = "Everything", kind = "video", folders = new[] { media } });
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        var second = await host.Client.PostAsJsonAsync("/api/media-server/libraries", new { name = "Shows", kind = "video", folders = new[] { shows } });
        second.StatusCode.Should().Be(HttpStatusCode.Created, "overlap is allowed");
        (await Json(second))["warnings"]!.AsArray().Select(w => w!.GetValue<string>())
            .Should().ContainSingle().Which.Should().Contain("Everything");

        var items = (await Json(await host.Client.GetAsync("/api/media-server/libraries")))["items"]!.AsArray();
        items.Should().HaveCount(2);
        items.Should().OnlyContain(i => i!["overlaps"]!.AsArray().Count == 1, "each library reports the other");
    }

    [Fact]
    public async Task Scan_queues_full_and_targeted_rescans_and_validates_the_folder()
    {
        using var work = new TempWorkDir();
        await using var host = await StartAsync();
        await EnableAsync(host);
        var movies = Folder(work, "movies");
        var alpha = Path.Combine(movies, "Alpha (2001)");
        WriteMedia(Path.Combine(alpha, "Alpha (2001).mkv"));
        var id = await CreateAsync(host, "Movies", "video", movies);
        await WaitForAsync(host, id, v => v["counts"]!["movies"]!.GetValue<int>() == 1 && Idle(v));

        WriteMedia(Path.Combine(alpha, "Alpha (2001) {edition-Director's Cut}.mkv"));
        var targeted = await host.Client.PostAsJsonAsync($"/api/media-server/libraries/{id}/scan", new { folder = alpha });
        targeted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await Json(targeted))["folder"]!.GetValue<string>().Should().Be(alpha);
        var view = await WaitForAsync(host, id, v => v["counts"]!["files"]!.GetValue<int>() == 2 && Idle(v));
        view["scan"]!["folder"]!.GetValue<string>().Should().Be(alpha, "the live status names the rescanned folder");
        view["counts"]!["movies"]!.GetValue<int>().Should().Be(1, "an edition is a version of the same movie");

        var full = await host.Client.PostAsync($"/api/media-server/libraries/{id}/scan", JsonContent.Create(new { }));
        full.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await Json(full))["folder"].Should().BeNull();

        foreach (var folder in new[] { "relative", Path.Combine(work.Path, "uploads", "elsewhere"), Path.GetTempPath() })
        {
            var bad = await host.Client.PostAsJsonAsync($"/api/media-server/libraries/{id}/scan", new { folder });
            bad.StatusCode.Should().Be(HttpStatusCode.BadRequest, folder);
            (await Json(bad))["error"]!.GetValue<string>().Should().Be("bad_request");
        }
        (await host.Client.PostAsJsonAsync("/api/media-server/libraries/9999/scan", new { })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_missing_file_guard_is_reported_and_scan_anyway_applies_the_changes()
    {
        using var work = new TempWorkDir();
        await using var host = await StartAsync();
        await EnableAsync(host);
        var movies = Folder(work, "movies");
        var paths = new[] { "Alpha (2001)", "Beta (2002)", "Gamma (2003)" }
            .Select(name => WriteMedia(Path.Combine(movies, name, name + ".mkv"))).ToList();
        var id = await CreateAsync(host, "Movies", "video", movies);
        await WaitForAsync(host, id, v => v["counts"]!["files"]!.GetValue<int>() == 3 && Idle(v));

        File.Delete(paths[0]);
        File.Delete(paths[1]);
        await host.Client.PostAsJsonAsync($"/api/media-server/libraries/{id}/scan", new { });
        var refused = await WaitForAsync(host, id, v => v["missingGuardTripped"]!.GetValue<bool>() && Idle(v));
        refused["warnings"]!.AsArray().Select(w => w!.GetValue<string>()).Should().Contain(w => w.Contains("missing-file guard"));
        refused["counts"]!["missingFiles"]!.GetValue<int>().Should().Be(0, "the guard changed nothing");

        var status = await Json(await host.Client.GetAsync($"/api/media-server/libraries/{id}/status"));
        status["missingGuardTripped"]!.GetValue<bool>().Should().BeTrue();
        status["scan"]!["state"]!.GetValue<string>().Should().Be("idle");

        await host.Client.PostAsJsonAsync($"/api/media-server/libraries/{id}/scan", new { ignoreMissingGuard = true });
        var applied = await WaitForAsync(host, id, v => v["counts"]!["missingFiles"]!.GetValue<int>() == 2 && Idle(v));
        applied["missingGuardTripped"]!.GetValue<bool>().Should().BeFalse();
        applied["counts"]!["movies"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task Failed_probes_are_counted_with_examples_and_can_be_retried()
    {
        using var work = new TempWorkDir();
        await using var host = await StartAsync();
        await EnableAsync(host);
        var music = Folder(work, "music");
        var broken = WriteMedia(Path.Combine(music, "Artist", "Album", "01 - Song.flac"));
        _probe.Failures[broken] = "Invalid data found when processing input";
        var id = await CreateAsync(host, "Music", "music", music);

        var failed = await WaitForAsync(host, id, v => v["counts"]!["probeErrors"]!.GetValue<int>() == 1 && Idle(v));
        var example = failed["probeErrors"]!.AsArray().Single()!;
        example["path"]!.GetValue<string>().Should().Be(broken);
        example["error"]!.GetValue<string>().Should().Contain("Invalid data");
        example["attempts"]!.GetValue<int>().Should().Be(1);

        _probe.Failures.Clear();
        var retry = await host.Client.PostAsync($"/api/media-server/libraries/{id}/retry-probes", null);
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(retry))["files"]!.GetValue<int>().Should().Be(1);
        await WaitForAsync(host, id, v => v["counts"]!["probeErrors"]!.GetValue<int>() == 0 && v["counts"]!["tracks"]!.GetValue<int>() == 1 && Idle(v));
    }

    [Fact]
    public async Task Deleting_a_library_keeps_catalog_items_and_user_state()
    {
        using var work = new TempWorkDir();
        await using var host = await StartAsync();
        await EnableAsync(host);
        var movies = Folder(work, "movies");
        WriteMedia(Path.Combine(movies, "Alpha (2001)", "Alpha (2001).mkv"));
        var id = await CreateAsync(host, "Movies", "video", movies);
        await WaitForAsync(host, id, v => v["counts"]!["movies"]!.GetValue<int>() == 1 && Idle(v));

        var factory = host.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>();
        int movieId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            movieId = await db.CatalogItems.Where(i => i.Type == CatalogItemType.Movie).Select(i => i.Id).SingleAsync();
            var user = new PlayerUser { Username = "viewer", DisplayName = "Viewer", PasswordHash = "x", CreatedAt = DateTime.UtcNow };
            db.PlayerUsers.Add(user);
            await db.SaveChangesAsync();
            db.UserItemStates.Add(new UserItemState { PlayerUserId = user.Id, CatalogItemId = movieId, PositionSeconds = 42, PlayCount = 1, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        (await host.Client.DeleteAsync($"/api/media-server/libraries/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);

        await using (var db = await factory.CreateDbContextAsync())
        {
            (await db.CatalogItems.SingleAsync(i => i.Id == movieId)).IsAvailable.Should().BeFalse();
            (await db.UserItemStates.SingleAsync()).PositionSeconds.Should().Be(42);
            (await db.LibraryFiles.SingleAsync()).MissingSince.Should().NotBeNull("an orphaned file enters the purge grace period");
        }
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private Task<MediaServerWebHost> StartAsync()
        => MediaServerWebHost.StartAsync(new FakeClusterRoleSource(), services => services.AddSingleton<IMediaProbe>(_probe));

    private static async Task EnableAsync(MediaServerWebHost host)
    {
        var current = await Json(await host.Client.GetAsync("/api/media-server/settings"));
        var settings = current["settings"]!.AsObject();
        settings["enabled"] = true;
        var response = await host.Client.PutAsync("/api/media-server/settings",
            new StringContent(settings.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<int> CreateAsync(MediaServerWebHost host, string name, string kind, string folder)
    {
        var response = await host.Client.PostAsJsonAsync("/api/media-server/libraries", new { name, kind, folders = new[] { folder }, scanIntervalMinutes = 0 });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await Json(response))["library"]!["id"]!.GetValue<int>();
    }

    private static string Folder(TempWorkDir work, string relative)
    {
        var path = Path.Combine(work.Path, "uploads", relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string WriteMedia(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new FakeMedia(), StoredJson.Options));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
        return path;
    }

    private static bool Idle(JsonNode view)
        => view["scan"]!["state"]!.GetValue<string>() == "idle" && !view["scan"]!["queued"]!.GetValue<bool>();

    private static async Task<JsonNode> WaitForAsync(MediaServerWebHost host, int id, Func<JsonNode, bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        JsonNode? view = null;
        while (DateTime.UtcNow < deadline)
        {
            view = await Json(await host.Client.GetAsync($"/api/media-server/libraries/{id}"));
            if (condition(view)) return view;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Library {id} never reached the expected state: {view?.ToJsonString()}");
    }

    private static async Task<JsonObject> Json(HttpResponseMessage response)
        => JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
}
