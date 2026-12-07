using FluentAssertions;
using Snacks.MediaServer.WatchImport;
using Snacks.Models;
using Xunit;
using Xunit.Abstractions;

namespace Snacks.Tests.MediaServer.WatchImport;

/// <summary> Runs only against a live Jellyfin: <c>SNACKS_LIVE_JELLYFIN_URL</c> and <c>SNACKS_LIVE_JELLYFIN_KEY</c> (an API key) set. </summary>
public sealed class LiveJellyfinFactAttribute : FactAttribute
{
    public LiveJellyfinFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SNACKS_LIVE_JELLYFIN_URL"))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SNACKS_LIVE_JELLYFIN_KEY")))
            Skip = "set SNACKS_LIVE_JELLYFIN_URL and SNACKS_LIVE_JELLYFIN_KEY to run against a live Jellyfin";
    }
}

/// <summary>
///     The Jellyfin source against a real server (opt-in, see <see cref="LiveJellyfinFactAttribute"/>): its identity, its users, and
///     every readable user's played and resumable movies and episodes, read through the same routes and parsing the import uses.
///     Nothing is written to the server.
/// </summary>
public sealed class LiveJellyfinTests(ITestOutputHelper output)
{
    private sealed class Connections(MediaServerIntegration jellyfin) : IWatchSourceIntegrations
    {
        public MediaServerIntegration Plex => new();

        public MediaServerIntegration Jellyfin => jellyfin;

        public Task<IReadOnlyList<string>> PlexRootsAsync(MediaServerIntegration plex) => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> JellyfinRootsAsync(MediaServerIntegration jellyfin) => Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class Clients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = TimeSpan.FromSeconds(30) };
    }

    [LiveJellyfinFact]
    public async Task A_live_jellyfin_gives_its_identity_users_and_each_readable_users_watched_and_in_progress_titles()
    {
        var connection = new MediaServerIntegration
        {
            BaseUrl = Environment.GetEnvironmentVariable("SNACKS_LIVE_JELLYFIN_URL")!, Token = Environment.GetEnvironmentVariable("SNACKS_LIVE_JELLYFIN_KEY")!, Enabled = true,
        };
        var source = new JellyfinWatchSource(new Clients(), new Connections(connection));
        source.Configured.Should().BeTrue();

        var server = await source.ServerIdAsync(CancellationToken.None);
        server.Should().NotBeNullOrWhiteSpace();
        var users = await source.UsersAsync(CancellationToken.None);
        users.Should().NotBeEmpty();
        output.WriteLine($"server {server}: {users.Count} users");

        foreach (var user in users.Where(u => u.Importable))
        {
            var history = await source.HistoryAsync(user.Id, CancellationToken.None);
            history.ServerId.Should().Be(server);
            output.WriteLine($"  {user.Name}{(user.Owner ? " (admin)" : "")}: {history.Titles.Count(t => t.Watched)} watched, {history.Titles.Count(t => !t.Watched)} in progress");
            foreach (var title in history.Titles)
            {
                output.WriteLine($"    {(title.Watched ? "watched" : $"at {title.PositionSeconds:0}s")} {title.Display} · plays {title.PlayCount} · last {title.LastPlayedAt:u} · " +
                                 $"tmdb {title.TmdbId} imdb {title.ImdbId} tvdb {title.TvdbId} · {title.Paths.Count} path(s)");
                title.Title.Should().NotBeNullOrWhiteSpace();
                (title.Watched || title.PositionSeconds > 0).Should().BeTrue("only watched or in-progress titles are read");
                title.Paths.Should().NotBeEmpty("Jellyfin names each item's file");
                if (title.Watched) title.PlayCount.Should().BeGreaterThan(0);
            }
            history.Titles.Select(t => t.Display).Should().OnlyHaveUniqueItems("an item both played and resumable is read once");
        }
    }
}
