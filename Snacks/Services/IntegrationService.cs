using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Snacks.Models;
using Snacks.Services.Tmdb;

namespace Snacks.Services;

/// <summary>
///     Handles third-party integration persistence plus live test-connection calls,
///     library-rescan triggers for Plex / Jellyfin, and per-item rescans in Sonarr / Radarr /
///     Lidarr after an encode replaces its original, optionally followed by a Sonarr / Radarr
///     rename of the replaced files. Sonarr / Radarr catalogues also feed the
///     original-language lookup.
/// </summary>
public sealed class IntegrationService
{
    private readonly ConfigFileService  _configFileService;
    private readonly IHttpClientFactory _httpClientFactory;
    private IntegrationConfig           _config;
    private readonly object             _lock = new();

    // Library-root caches. 10-minute TTL is long enough to avoid per-encode
    // lookups on a busy queue, short enough that library edits pick up on a
    // reasonable timescale.
    private static readonly TimeSpan _rootCacheTtl = TimeSpan.FromMinutes(10);

    // Failure suppression for the Arr catalogue fetch. Dispatches are serialized
    // in the scheduler, so without this a slow/unreachable Sonarr/Radarr costs a
    // full HttpClient timeout on every single dispatch of a busy queue.
    private static readonly TimeSpan _arrFailureCacheTtl = TimeSpan.FromMinutes(3);
    private readonly Dictionary<string, (DateTime expires, IReadOnlyList<LibraryRoot> roots)> _plexRootsCache     = new();
    private readonly Dictionary<string, (DateTime expires, IReadOnlyList<LibraryRoot> roots)> _jellyfinRootsCache = new();
    private readonly Dictionary<string, (DateTime expires, IReadOnlyList<LibraryRoot> roots)> _lidarrRootsCache   = new();
    private readonly object _rootsLock = new();

    public IntegrationService(ConfigFileService configFileService, IHttpClientFactory httpClientFactory)
    {
        ArgumentNullException.ThrowIfNull(configFileService);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _configFileService = configFileService;
        _httpClientFactory = httpClientFactory;
        _config            = EnvConfigOverrides.Apply(
            _configFileService.Load<IntegrationConfig>("integrations.json"),
            EnvConfigOverrides.IntegrationsPrefix);
    }

    /******************************************************************
     *  Config Persistence
     ******************************************************************/

    /// <summary> Returns the current integration configuration. </summary>
    public IntegrationConfig GetConfig()
    {
        lock (_lock) return _config;
    }

    /// <summary> Replaces the active integration configuration and persists it to disk. </summary>
    /// <param name="config"> The new configuration to apply. </param>
    public void SaveConfig(IntegrationConfig config)
    {
        lock (_lock)
        {
            // Fields driven by SNACKS_INTEG_* env vars keep their on-disk values in the
            // file (unsetting a var reverts cleanly); the live config gets env re-applied.
            var fileState = _configFileService.Load<IntegrationConfig>("integrations.json");
            EnvConfigOverrides.RestoreLockedValues(config, fileState, EnvConfigOverrides.IntegrationsPrefix);
            _configFileService.Save("integrations.json", config);
            _config = EnvConfigOverrides.Apply(config, EnvConfigOverrides.IntegrationsPrefix);
            // Credentials or base URL may have changed — drop the library-root caches.
            lock (_rootsLock)
            {
                _plexRootsCache.Clear();
                _jellyfinRootsCache.Clear();
                _lidarrRootsCache.Clear();
                _arrCatalogCache.Clear();
            }
            // The TVDB bearer token isn't keyed to the API key — a changed key would
            // otherwise keep using the previous token until it expired or 401'd.
            lock (_tvdbLock) _tvdbToken = null;
        }
    }

    /******************************************************************
     *  Test Connections
     ******************************************************************/

    /// <summary>
    ///     Sends a test request to the Plex identity endpoint and returns whether
    ///     the connection succeeded along with a status message.
    /// </summary>
    /// <param name="baseUrl"> The base URL of the Plex server. </param>
    /// <param name="token"> The Plex authentication token. </param>
    public async Task<(bool ok, string message)> TestPlexAsync(string baseUrl, string token)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
            return (false, "Base URL and token required");
        try
        {
            var http     = _httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            var url      = baseUrl.TrimEnd('/') + "/identity";
            var req      = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("X-Plex-Token", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return (false, $"HTTP {(int)resp.StatusCode}");
            return (true, "Plex connection OK");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    ///     Sends a test request to the Jellyfin system-info endpoint and returns whether
    ///     the connection succeeded along with a status message.
    /// </summary>
    /// <param name="baseUrl"> The base URL of the Jellyfin server. </param>
    /// <param name="apiKey"> The Jellyfin API key. </param>
    public async Task<(bool ok, string message)> TestJellyfinAsync(string baseUrl, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey))
            return (false, "Base URL and API key required");
        try
        {
            var http     = _httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            var url      = baseUrl.TrimEnd('/') + "/System/Info";
            var req      = new HttpRequestMessage(HttpMethod.Get, url);
            AddJellyfinAuth(req, apiKey);
            using var resp = await http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return (false, $"HTTP {(int)resp.StatusCode}");
            return (true, "Jellyfin connection OK");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    ///     Sends a test request to the Sonarr, Radarr, or Lidarr system-status endpoint and
    ///     returns whether the connection succeeded along with a status message.
    /// </summary>
    /// <param name="baseUrl"> The base URL of the Arr instance. </param>
    /// <param name="apiKey"> The Arr API key. </param>
    /// <param name="flavor"> Display name for logging ("Sonarr", "Radarr", or "Lidarr"). </param>
    /// <param name="apiVersion"> API path version — <c>"v3"</c> for Sonarr/Radarr, <c>"v1"</c> for Lidarr. </param>
    public async Task<(bool ok, string message)> TestArrAsync(string baseUrl, string apiKey, string flavor, string apiVersion = "v3")
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey))
            return (false, "Base URL and API key required");
        try
        {
            var http     = _httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            var url      = baseUrl.TrimEnd('/') + $"/api/{apiVersion}/system/status";
            var req      = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
            using var resp = await http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return (false, $"HTTP {(int)resp.StatusCode}");
            return (true, $"{flavor} connection OK");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /******************************************************************
     *  Library Rescans
     ******************************************************************/

    /// <summary>
    ///     Triggers a library rescan on any enabled media server with rescan-on-complete
    ///     enabled. When <paramref name="completedFilePath"/> is provided, each server
    ///     attempts a per-item scan scoped to that file (remapping the path through the
    ///     server's own library roots so Docker/bind-mount layouts work); if the scoped
    ///     call fails or no matching library root is found, falls back to a full refresh.
    ///     Only libraries of the file's kind are considered (music libraries for music), and
    ///     a server with no library of that kind is skipped rather than fully refreshed.
    ///     Best-effort: logs and swallows individual errors.
    /// </summary>
    /// <param name="completedFilePath">
    ///     Absolute path of the file that just finished encoding <i>as Snacks sees it</i>.
    ///     <see langword="null"/> or empty triggers a full library refresh on each server.
    /// </param>
    /// <param name="kind"> Whether the file is music or video, which decides the libraries it can belong to. </param>
    public async Task TriggerRescansAsync(string? completedFilePath, MediaKind kind)
    {
        IntegrationConfig cfg;
        lock (_lock) cfg = _config;

        var tasks = new List<Task>();
        if (cfg.Plex.Enabled && cfg.Plex.RescanOnComplete && !string.IsNullOrWhiteSpace(cfg.Plex.BaseUrl))
            tasks.Add(PlexRescanAsync(cfg.Plex, completedFilePath, kind));
        if (cfg.Jellyfin.Enabled && cfg.Jellyfin.RescanOnComplete && !string.IsNullOrWhiteSpace(cfg.Jellyfin.BaseUrl))
            tasks.Add(JellyfinRescanAsync(cfg.Jellyfin, completedFilePath, kind));

        if (tasks.Count == 0) return;
        try
        {
            await Task.WhenAll(tasks);
        }
        catch
        {
            /* individual errors are logged inside PlexRescanAsync / JellyfinRescanAsync */
        }
    }

    private async Task PlexRescanAsync(MediaServerIntegration p, string? snacksFilePath, MediaKind kind)
    {
        try
        {
            var http     = _httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            var baseUrl  = p.BaseUrl.TrimEnd('/');

            // Try scoped: remap the Snacks file path into a path within one of
            // Plex's library roots, then refresh only that directory.
            if (!string.IsNullOrWhiteSpace(snacksFilePath))
            {
                var roots = RootsForKind(await GetPlexRootsAsync(http, baseUrl, p.Token), kind, PlexMusicSectionType);
                if (roots == null)
                {
                    Log.Information($"Plex: no {KindLabel(kind)} library; skipping rescan for '{snacksFilePath}'");
                    return;
                }

                var hit = MapPath(snacksFilePath, roots);
                if (hit != null)
                {
                    var scopeDir = ParentDirectory(hit.MappedPath) ?? hit.Root.Path;
                    var scoped   = $"{baseUrl}/library/sections/{hit.Root.Id}/refresh?path={Uri.EscapeDataString(scopeDir)}";
                    var sReq     = new HttpRequestMessage(HttpMethod.Get, scoped);
                    sReq.Headers.TryAddWithoutValidation("X-Plex-Token", p.Token);
                    using var sResp = await http.SendAsync(sReq);
                    if (sResp.IsSuccessStatusCode) return;
                    Log.Warning($"Plex scoped rescan failed (HTTP {(int)sResp.StatusCode}); falling back to full refresh");
                }
                else
                {
                    Log.Information($"Plex: no library root matched '{snacksFilePath}'; falling back to full refresh");
                }
            }

            // Fallback: refresh every section.
            var url = baseUrl + "/library/sections/all/refresh";
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("X-Plex-Token", p.Token);
            using var resp = await http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
                Log.Warning($"Plex rescan failed: HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            Log.Warning($"Plex rescan error: {ex.Message}");
        }
    }

    private async Task JellyfinRescanAsync(MediaServerIntegration j, string? snacksFilePath, MediaKind kind)
    {
        try
        {
            var http     = _httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            var baseUrl  = j.BaseUrl.TrimEnd('/');

            // Try scoped: remap the Snacks file path into a path within one of
            // Jellyfin's library roots, then notify Jellyfin about that single file.
            if (!string.IsNullOrWhiteSpace(snacksFilePath))
            {
                var roots = RootsForKind(await GetJellyfinRootsAsync(http, baseUrl, j.Token), kind, JellyfinMusicCollectionType);
                if (roots == null)
                {
                    Log.Information($"Jellyfin: no {KindLabel(kind)} library; skipping rescan for '{snacksFilePath}'");
                    return;
                }

                var hit = MapPath(snacksFilePath, roots);
                if (hit != null)
                {
                    var body = JsonSerializer.Serialize(new
                    {
                        Updates = new[] { new { Path = hit.MappedPath, UpdateType = "Modified" } }
                    });
                    var url = baseUrl + "/Library/Media/Updated";
                    var req = new HttpRequestMessage(HttpMethod.Post, url)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json"),
                    };
                    AddJellyfinAuth(req, j.Token);
                    using var resp = await http.SendAsync(req);
                    if (resp.IsSuccessStatusCode) return;
                    Log.Warning($"Jellyfin scoped rescan failed (HTTP {(int)resp.StatusCode}); falling back to full refresh");
                }
                else
                {
                    Log.Information($"Jellyfin: no library root matched '{snacksFilePath}'; falling back to full refresh");
                }
            }

            // Fallback: full library refresh.
            var fullUrl = baseUrl + "/Library/Refresh";
            var fullReq = new HttpRequestMessage(HttpMethod.Post, fullUrl);
            AddJellyfinAuth(fullReq, j.Token);
            using var fullResp = await http.SendAsync(fullReq);
            if (!fullResp.IsSuccessStatusCode)
                Log.Warning($"Jellyfin rescan failed: HTTP {(int)fullResp.StatusCode}");
        }
        catch (Exception ex)
        {
            Log.Warning($"Jellyfin rescan error: {ex.Message}");
        }
    }

    /******************************************************************
     *  Library Roots (shared shape)
     ******************************************************************/

    /// <summary> A single filesystem root scanned by a media server library/section. </summary>
    /// <param name="Id">   Opaque identifier used in scoped-refresh URLs (Plex section key; Jellyfin virtual-folder name). </param>
    /// <param name="Path"> Filesystem path as the media server sees it.                                                   </param>
    /// <param name="Type"> The library's content type as the server reports it (Plex section type; Jellyfin CollectionType). </param>
    private sealed record LibraryRoot(string Id, string Path, string? Type = null);

    // Content types that mark a music library: Plex section type, Jellyfin CollectionType.
    private const string PlexMusicSectionType        = "artist";
    private const string JellyfinMusicCollectionType = "music";

    /// <summary>
    ///     The library roots a file of <paramref name="kind"/> can live in: music libraries for
    ///     music, every other library for video. <see langword="null"/> when the server lists
    ///     libraries but none of that kind, so the file can't be in it and a full refresh would
    ///     rescan everything for nothing. An empty list (the lookup failed) passes through so
    ///     the caller keeps its full-refresh fallback.
    /// </summary>
    private static IReadOnlyList<LibraryRoot>? RootsForKind(IReadOnlyList<LibraryRoot> roots, MediaKind kind, string musicType)
    {
        if (roots.Count == 0) return roots;
        var forKind = roots
            .Where(r => string.Equals(r.Type, musicType, StringComparison.OrdinalIgnoreCase) == (kind == MediaKind.Music))
            .ToList();
        return forKind.Count > 0 ? forKind : null;
    }

    private static string KindLabel(MediaKind kind) => kind == MediaKind.Music ? "music" : "video";

    /// <summary>
    ///     Authenticates a Jellyfin request. Current Jellyfin ships with legacy authorization
    ///     disabled and answers the old <c>X-Emby-Token</c> header with 401; this header form
    ///     works on current and older releases alike.
    /// </summary>
    private static void AddJellyfinAuth(HttpRequestMessage req, string apiKey) =>
        req.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{apiKey}\"");

    /// <summary> Authenticates a Jellyfin request as <see cref="AddJellyfinAuth"/> does (the media server's watch-history import). </summary>
    /// <param name="request"> The request. </param>
    /// <param name="apiKey"> The Jellyfin API key. </param>
    internal static void AuthorizeJellyfin(HttpRequestMessage request, string apiKey) => AddJellyfinAuth(request, apiKey);

    /// <summary>
    ///     A Plex server's video library folders as Plex sees them (music and photo libraries left out), cached as the rescan
    ///     lookups are: the media server's watch-history import maps Snacks paths onto them (<see cref="MapLibraryPath"/>). Empty on
    ///     failure.
    /// </summary>
    /// <param name="baseUrl"> The server's base URL. </param>
    /// <param name="token"> The owner's token. </param>
    internal async Task<IReadOnlyList<string>> PlexVideoRootsAsync(string baseUrl, string token)
        => (await GetPlexRootsAsync(_httpClientFactory.CreateClient(), baseUrl.TrimEnd('/'), token))
           .Where(r => r.Type is not ("artist" or "photo")).Select(r => r.Path).Distinct().ToList();

    /// <summary> A Jellyfin server's video library folders as it sees them (music left out), as <see cref="PlexVideoRootsAsync"/>. </summary>
    /// <param name="baseUrl"> The server's base URL. </param>
    /// <param name="apiKey"> The API key. </param>
    internal async Task<IReadOnlyList<string>> JellyfinVideoRootsAsync(string baseUrl, string apiKey)
        => (await GetJellyfinRootsAsync(_httpClientFactory.CreateClient(), baseUrl.TrimEnd('/'), apiKey))
           .Where(r => !string.Equals(r.Type, JellyfinMusicCollectionType, StringComparison.OrdinalIgnoreCase) && !string.Equals(r.Type, "photos", StringComparison.OrdinalIgnoreCase))
           .Select(r => r.Path).Distinct().ToList();

    /// <summary> Result of a path-remap attempt. </summary>
    /// <param name="Root">       The library root that matched.                 </param>
    /// <param name="MappedPath"> The Snacks file path translated into that root. </param>
    private sealed record PathMapping(LibraryRoot Root, string MappedPath);

    /// <summary>
    ///     Shares the established Docker/bind-mount mapping (<see cref="MapPath"/>) with the media server's exact
    ///     Sonarr/Radarr file matching: the Snacks path rewritten onto <paramref name="providerRoot"/>, or
    ///     <see langword="null"/> when no trailing segment of the root appears in the path.
    /// </summary>
    /// <param name="snacksFilePath"> A file path as Snacks sees it. </param>
    /// <param name="providerRoot"> A movie/series folder as the Arr sees it. </param>
    internal static string? MapLibraryPath(string snacksFilePath, string providerRoot) =>
        MapPath(snacksFilePath, [new LibraryRoot("catalog", providerRoot)])?.MappedPath;

    /// <summary>
    ///     Given a Snacks file path, finds the <paramref name="roots"/> entry whose
    ///     trailing path segments also appear in the Snacks path, and returns the
    ///     Snacks path rewritten onto that root. Handles Docker/bind-mount layouts
    ///     where e.g. Snacks sees <c>/media/movies/X.mkv</c> and Plex sees
    ///     <c>/data/movies/X.mkv</c> — both share the <c>movies</c> anchor segment.
    /// </summary>
    /// <returns> The best mapping, or <see langword="null"/> if no root shares a segment with the Snacks path. </returns>
    private static PathMapping? MapPath(string snacksFilePath, IReadOnlyList<LibraryRoot> roots)
    {
        if (string.IsNullOrWhiteSpace(snacksFilePath) || roots.Count == 0) return null;

        var snacksSegs = SplitPathSegments(snacksFilePath);
        if (snacksSegs.Length == 0) return null;

        PathMapping? best  = null;
        var          bestK = 0;

        foreach (var root in roots)
        {
            var rootSegs = SplitPathSegments(root.Path);
            if (rootSegs.Length == 0) continue;

            // Walk the root's trailing-segment count k from largest possible down
            // to 1. The longest k that still appears contiguously in the Snacks
            // path wins — that's the deepest anchor we can align on.
            var maxK = Math.Min(rootSegs.Length, snacksSegs.Length);
            for (var k = maxK; k >= 1; k--)
            {
                if (k <= bestK) break; // can't improve

                var tail        = rootSegs[^k..];
                var idx         = FindSubsequence(snacksSegs, tail);
                if (idx < 0) continue;

                // Remaining Snacks segments after the matched anchor become the
                // suffix we append to the root (which already ends in the anchor).
                var remainder = snacksSegs[(idx + tail.Length)..];
                var rooted    = JoinOntoRoot(root.Path, remainder);
                best          = new PathMapping(root, rooted);
                bestK         = k;
                break;
            }
        }

        return best;
    }

    /// <summary> Splits a filesystem path into non-empty segments, normalizing both separators. </summary>
    private static string[] SplitPathSegments(string path) =>
        path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    ///     Case-insensitive contiguous-subsequence search. Returns the index of
    ///     <paramref name="needle"/>'s first occurrence in <paramref name="haystack"/>, or -1.
    /// </summary>
    private static int FindSubsequence(string[] haystack, string[] needle)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length) return -1;
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (!string.Equals(haystack[i + j], needle[j], StringComparison.OrdinalIgnoreCase))
                {
                    match = false;
                    break;
                }
            }
            if (match) return i;
        }
        return -1;
    }

    /// <summary>
    ///     Joins <paramref name="remainder"/> onto <paramref name="rootPath"/>, preserving
    ///     the root's separator style so the media server sees a path it recognizes.
    /// </summary>
    private static string JoinOntoRoot(string rootPath, string[] remainder)
    {
        if (remainder.Length == 0) return rootPath;
        var sep      = rootPath.Contains('\\') && !rootPath.Contains('/') ? '\\' : '/';
        var trimmed  = rootPath.TrimEnd('/', '\\');
        return trimmed + sep + string.Join(sep, remainder);
    }

    /******************************************************************
     *  Plex Library Roots
     ******************************************************************/

    /// <summary>
    ///     Returns the Plex library sections (one <see cref="LibraryRoot"/> per
    ///     Location entry), cached for <see cref="_rootCacheTtl"/>. Empty list on
    ///     failure (caller then falls back to a full refresh).
    /// </summary>
    private async Task<IReadOnlyList<LibraryRoot>> GetPlexRootsAsync(HttpClient http, string baseUrl, string token)
    {
        var cacheKey = baseUrl + "|" + token;
        lock (_rootsLock)
        {
            if (_plexRootsCache.TryGetValue(cacheKey, out var entry) && entry.expires > DateTime.UtcNow)
                return entry.roots;
        }

        IReadOnlyList<LibraryRoot> fetched = Array.Empty<LibraryRoot>();
        try
        {
            var url = baseUrl + "/library/sections";
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("X-Plex-Token", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await http.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                fetched  = ParsePlexRoots(json);
            }
            else
            {
                Log.Warning($"Plex section lookup failed: HTTP {(int)resp.StatusCode}");
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"Plex section lookup error: {ex.Message}");
        }

        lock (_rootsLock)
        {
            _plexRootsCache[cacheKey] = (DateTime.UtcNow + _rootCacheTtl, fetched);
        }
        return fetched;
    }

    /// <summary>
    ///     Flattens <c>MediaContainer.Directory[*].Location[*].path</c> into one
    ///     <see cref="LibraryRoot"/> per (section, location) pair.
    /// </summary>
    private static IReadOnlyList<LibraryRoot> ParsePlexRoots(string json)
    {
        var list = new List<LibraryRoot>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("MediaContainer", out var mc)) return list;
            if (!mc.TryGetProperty("Directory", out var dirs) || dirs.ValueKind != JsonValueKind.Array) return list;

            foreach (var d in dirs.EnumerateArray())
            {
                var key  = d.TryGetProperty("key", out var k) ? k.GetString() : null;
                if (string.IsNullOrEmpty(key)) continue;
                var type = d.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (!d.TryGetProperty("Location", out var locs) || locs.ValueKind != JsonValueKind.Array) continue;

                foreach (var loc in locs.EnumerateArray())
                    if (loc.TryGetProperty("path", out var p) && p.GetString() is { Length: > 0 } path)
                        list.Add(new LibraryRoot(key!, path, type));
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"Plex section parse error: {ex.Message}");
        }
        return list;
    }

    /******************************************************************
     *  Jellyfin Library Roots
     ******************************************************************/

    /// <summary>
    ///     Returns Jellyfin's virtual-folder roots (one <see cref="LibraryRoot"/>
    ///     per Locations entry), cached for <see cref="_rootCacheTtl"/>. Empty
    ///     list on failure (caller then falls back to a full refresh).
    /// </summary>
    private async Task<IReadOnlyList<LibraryRoot>> GetJellyfinRootsAsync(HttpClient http, string baseUrl, string apiKey)
    {
        var cacheKey = baseUrl + "|" + apiKey;
        lock (_rootsLock)
        {
            if (_jellyfinRootsCache.TryGetValue(cacheKey, out var entry) && entry.expires > DateTime.UtcNow)
                return entry.roots;
        }

        IReadOnlyList<LibraryRoot> fetched = Array.Empty<LibraryRoot>();
        try
        {
            var url = baseUrl + "/Library/VirtualFolders";
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            AddJellyfinAuth(req, apiKey);
            using var resp = await http.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                fetched  = ParseJellyfinRoots(json);
            }
            else
            {
                Log.Warning($"Jellyfin library lookup failed: HTTP {(int)resp.StatusCode}");
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"Jellyfin library lookup error: {ex.Message}");
        }

        lock (_rootsLock)
        {
            _jellyfinRootsCache[cacheKey] = (DateTime.UtcNow + _rootCacheTtl, fetched);
        }
        return fetched;
    }

    /// <summary>
    ///     Flattens the <c>/Library/VirtualFolders</c> response into one
    ///     <see cref="LibraryRoot"/> per (virtual-folder, location) pair. The
    ///     Id field holds the virtual-folder name, which isn't used in scoped
    ///     calls but lets us log which library matched.
    /// </summary>
    private static IReadOnlyList<LibraryRoot> ParseJellyfinRoots(string json)
    {
        var list = new List<LibraryRoot>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

            foreach (var folder in doc.RootElement.EnumerateArray())
            {
                var name = folder.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "";
                var type = folder.TryGetProperty("CollectionType", out var ct) && ct.ValueKind == JsonValueKind.String
                    ? ct.GetString()
                    : null;
                if (!folder.TryGetProperty("Locations", out var locs) || locs.ValueKind != JsonValueKind.Array) continue;

                foreach (var loc in locs.EnumerateArray())
                    if (loc.GetString() is { Length: > 0 } path)
                        list.Add(new LibraryRoot(name, path, type));
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"Jellyfin library parse error: {ex.Message}");
        }
        return list;
    }

    /******************************************************************
     *  Arr Rescans
     ******************************************************************/

    /// <summary>
    ///     How long a series, movie, or album folder must go without another replaced file
    ///     before its Arr is asked to rescan it, so a season or album coalesces into one
    ///     scan. Settable for tests.
    /// </summary>
    internal TimeSpan RescanQuietPeriod { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary> Gap between Radarr command-status polls while waiting to restore monitoring. Settable for tests. </summary>
    internal TimeSpan ArrCommandPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    // Bounds the re-arms after an Arr merges a request into a scan that's already running.
    private const int ArrRescanMaxRearms = 5;

    // How long to wait for a Radarr rescan (which may queue behind other Radarr work)
    // before giving up on restoring the movie's monitored flag.
    private static readonly TimeSpan _arrCommandWaitLimit = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     A resolved rescan: the Arr to ask and the command that rescans only the replaced
    ///     file's series, movie, or album folder.
    /// </summary>
    /// <param name="Flavor">        "Sonarr", "Radarr", or "Lidarr" (logging).                  </param>
    /// <param name="Arr">           Connection the command is posted to.                       </param>
    /// <param name="ApiVersion">    <c>"v3"</c> for Sonarr/Radarr, <c>"v1"</c> for Lidarr.        </param>
    /// <param name="Scope">         What gets rescanned, as the Arr names it (series/movie/album folder). </param>
    /// <param name="Command">       Body for <c>POST /api/{ApiVersion}/command</c>.                </param>
    /// <param name="RadarrMovieId"> The Radarr movie being rescanned, so its monitored flag can be guarded. </param>
    /// <param name="ItemId">        The Sonarr series or Radarr movie being rescanned (its rename names it). </param>
    private sealed record ArrRescanTarget(string Flavor, ArrIntegration Arr, string ApiVersion, string Scope, object Command,
                                          int? RadarrMovieId = null, int? ItemId = null);

    // Debounce state per scope key ("{flavor}|{baseUrl}|{scope}"). Ticket identifies the newest
    // pending request (only it fires); LastCommandId is the command an Arr last returned for
    // the scope, which tells a merged response apart from a freshly queued scan. Replaced holds
    // the originals (Snacks paths) replaced since the scope's last scan, so the request that fires
    // can rename every one of them, those of the requests it superseded included.
    private sealed class RescanState
    {
        public long     Ticket;
        public int?     LastCommandId;
        public DateTime Touched;
        public readonly HashSet<string> Replaced = new(StringComparer.Ordinal);
    }

    /// <summary>
    ///     Called after Sonarr or Radarr renamed a replacement. The transcoder tracks the original path,
    ///     the library tracks the placed path (possibly a new container), and both need the final name.
    /// </summary>
    public Func<string, string, string, Task>? FileRenamed { get; set; }

    /// <summary>Holds the affected paths out of library scans while the rename command runs.</summary>
    internal Func<string[], IDisposable?>? BeginRename { get; set; }
    private readonly Dictionary<string, RescanState> _rescanStates = new();
    private readonly object _rescanLock = new();
    private long _rescanTicketSeq;

    /// <summary>
    ///     Asks the owning Arr to rescan the series, movie, or album of a file whose original
    ///     was just replaced. The Arrs track individual files, so a replacement (new extension,
    ///     or new size and codec under the same name) reads as missing or stale until that folder
    ///     is rescanned; the scan drops the old file record and imports the new file in place.
    ///     Each command is scoped to one item — never a library-wide scan — and debounced per
    ///     item by <see cref="RescanQuietPeriod"/>. Fire-and-forget; no-op when no relevant
    ///     Arr is enabled.
    /// </summary>
    /// <param name="originalPath"> Path of the replaced original <i>as Snacks sees it</i>. </param>
    /// <param name="kind">         Music goes to Lidarr; video to Sonarr or Radarr.     </param>
    public void QueueArrRescan(string originalPath, MediaKind kind)
    {
        if (string.IsNullOrWhiteSpace(originalPath)) return;

        IntegrationConfig cfg;
        lock (_lock) cfg = _config;
        _ = RescanAsync(originalPath, kind, cfg);
    }

    private async Task RescanAsync(string path, MediaKind kind, IntegrationConfig cfg)
    {
        // The filename pattern decides which of Sonarr/Radarr is asked first; the other is
        // tried when the first has no match, so an episode without SxxEyy naming (or a
        // movie that looks like one) still finds its owner.
        (string flavor, ArrIntegration arr)[] candidates = kind == MediaKind.Music
            ? [("Lidarr", cfg.Lidarr)]
            : MediaTypeDetector.Classify(path) == MediaTypeDetector.MediaKind.Tv
                ? [("Sonarr", cfg.Sonarr), ("Radarr", cfg.Radarr)]
                : [("Radarr", cfg.Radarr), ("Sonarr", cfg.Sonarr)];
        var usable = candidates
            .Where(c => c.arr.Enabled && !string.IsNullOrWhiteSpace(c.arr.BaseUrl) && !string.IsNullOrWhiteSpace(c.arr.ApiKey))
            .ToList();
        if (usable.Count == 0) return;

        try
        {
            ArrRescanTarget? target = null;
            foreach (var (flavor, arr) in usable)
            {
                target = await ResolveRescanTargetAsync(flavor, arr, path);
                if (target != null) break;
            }

            if (target == null)
            {
                // No library-wide fallback as with Plex/Jellyfin: a full scan per encode would
                // be heavy on large libraries, and an unmatched path isn't in the Arr anyway.
                var sought = usable.Select(c => c.flavor switch
                {
                    "Sonarr" => "Sonarr series",
                    "Radarr" => "Radarr movie",
                    _        => "Lidarr root folder",
                });
                Log.Information($"No {string.Join(" or ", sought)} matched '{path}'; skipping rescan");
                return;
            }

            await DebouncedRescanAsync(target, rearms: 0, [path]);
        }
        catch (Exception ex)
        {
            Log.Warning($"Arr rescan error: {ex.Message}");
        }
    }

    /// <summary>
    ///     Finds what <paramref name="flavor"/> should rescan for <paramref name="path"/>:
    ///     Lidarr's album folder (by mapping onto its root folders) or the Sonarr series /
    ///     Radarr movie whose folder lines up with the path. <see langword="null"/> when nothing matches.
    /// </summary>
    private async Task<ArrRescanTarget?> ResolveRescanTargetAsync(string flavor, ArrIntegration arr, string path)
    {
        if (flavor == "Lidarr")
        {
            var http     = _httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            var roots    = await GetLidarrRootsAsync(http, arr.BaseUrl.TrimEnd('/'), arr.ApiKey);
            var hit      = MapPath(path, roots);
            if (hit == null) return null;

            var folder = ParentDirectory(hit.MappedPath) ?? hit.Root.Path;
            return new ArrRescanTarget(flavor, arr, "v1", folder, new
            {
                name          = "RescanFolders",
                folders       = new[] { folder },
                // The command's own default is true (the scheduled-task setting); rescanning an
                // existing album folder must never add artists as a side effect.
                addNewArtists = false,
            });
        }

        // Same anchor matching as library roots, with each series/movie folder as a root:
        // the entry whose trailing directory names appear deepest in the Snacks path wins,
        // so mounts that differ between Snacks and the Arr still line up.
        var isSeries = flavor == "Sonarr";
        var catalog  = await GetArrCatalogAsync(arr, isSeries, CancellationToken.None);
        var match    = MapPath(path, catalog.Select(e => new LibraryRoot(e.Id.ToString(), e.Path)).ToList());
        if (match == null) return null;

        var id = int.Parse(match.Root.Id);
        return isSeries
            ? new ArrRescanTarget(flavor, arr, "v3", match.Root.Path, new { name = "RescanSeries", seriesId = id }, ItemId: id)
            : new ArrRescanTarget(flavor, arr, "v3", match.Root.Path, new { name = "RescanMovie",  movieId  = id },
                                  RadarrMovieId: id, ItemId: id);
    }

    /// <summary>
    ///     Waits out <see cref="RescanQuietPeriod"/> for <paramref name="key"/>, recording <paramref name="replaced"/> as
    ///     waiting for the scope's next scan.
    /// </summary>
    /// <returns>
    ///     The originals replaced since the scope's last scan (this request's and those of the requests it superseded),
    ///     or <see langword="null"/> when a later request for the same key re-armed the timer — that one fires instead.
    /// </returns>
    private async Task<IReadOnlyList<string>?> WaitForQuietAsync(string key, IReadOnlyList<string> replaced)
    {
        long ticket;
        lock (_rescanLock)
        {
            var stale = _rescanStates.Where(kv => kv.Value.Touched < DateTime.UtcNow.AddHours(-1)).Select(kv => kv.Key).ToList();
            foreach (var k in stale) _rescanStates.Remove(k);

            if (!_rescanStates.TryGetValue(key, out var state)) _rescanStates[key] = state = new RescanState();
            state.Ticket  = ticket = ++_rescanTicketSeq;
            state.Touched = DateTime.UtcNow;
            state.Replaced.UnionWith(replaced);
        }

        await Task.Delay(RescanQuietPeriod);

        lock (_rescanLock)
        {
            if (!_rescanStates.TryGetValue(key, out var state) || state.Ticket != ticket) return null;
            var taken = state.Replaced.ToList();
            state.Replaced.Clear();
            return taken;
        }
    }

    private async Task DebouncedRescanAsync(ArrRescanTarget target, int rearms, IReadOnlyList<string> replaced)
    {
        var key = $"{target.Flavor}|{target.Arr.BaseUrl.TrimEnd('/')}|{target.Scope}";
        if (await WaitForQuietAsync(key, replaced) is not { } scanned) return;

        int? lastCommandId;
        lock (_rescanLock)
            lastCommandId = _rescanStates.TryGetValue(key, out var state) ? state.LastCommandId : null;

        // With "Unmonitor Deleted Movies" on, Radarr unmonitors a movie as soon as its old
        // file is found missing — even though this same scan imports the replacement
        // (Sonarr defers that decision until after the scan; Radarr doesn't). Note the
        // flag first so it can be put back.
        var restoreMonitoring = target.RadarrMovieId is int movieId
                                && await GetRadarrMonitoredAsync(target.Arr, movieId) == true;

        var command = await PostArrCommandAsync(target);
        if (command == null) return;

        lock (_rescanLock)
        {
            if (_rescanStates.TryGetValue(key, out var state))
            {
                state.LastCommandId = command.Value.id;
                state.Touched       = DateTime.UtcNow;
            }
        }

        // The Arrs fold a new command into an identical one that is queued *or already
        // running* and answer with that command. Getting our previous id back as "started"
        // means the scan may have listed the folder before this file landed, so re-arm for
        // a fresh scan once it's done.
        var rearm = command.Value.id is int mergedId && mergedId == lastCommandId
                    && string.Equals(command.Value.status, "started", StringComparison.OrdinalIgnoreCase)
                    && rearms < ArrRescanMaxRearms;

        // A rename waits for the scan that reads the new file's media details, so it follows the last scan, never a
        // merged one; a scan Snacks can't follow (no command id) gets none.
        var renames = target.Arr.RenameAfterRescan && target.Flavor is "Sonarr" or "Radarr" && target.ItemId != null
            ? scanned
            : [];

        // Without a command id the scan can't be followed, so there's nothing to wait on.
        string? scanStatus = null;
        if (command.Value.id is int commandId && (restoreMonitoring || (renames.Count > 0 && !rearm)))
            scanStatus = await WaitForArrCommandAsync(target, commandId);

        if (restoreMonitoring && command.Value.id != null)
            await RestoreRadarrMonitoringAsync(target, scanStatus);

        if (rearm)
        {
            await DebouncedRescanAsync(target, rearms + 1, scanned);
            return;
        }

        if (renames.Count == 0) return;
        if (command.Value.id == null)
            Log.Information($"{target.Flavor}: rescan of '{target.Scope}' has no command id to follow; not renaming its files");
        else if (scanStatus == "completed")
            await RenameReplacedAsync(target, renames);
        else
            Log.Warning($"{target.Flavor}: rescan of '{target.Scope}' ended {scanStatus ?? "unread"}; not renaming its files");
    }

    /// <summary> Posts <paramref name="command"/> (default: <paramref name="target"/>'s rescan) to <paramref name="target"/>'s Arr. </summary>
    /// <param name="target">  The Arr and scope. </param>
    /// <param name="command"> Body for <c>POST /api/{ApiVersion}/command</c>; null for the rescan. </param>
    /// <param name="what">    What the command does, for the log ("rescan", "rename"). </param>
    /// <returns>
    ///     The command id (<see langword="null"/> if the response had none) and status the Arr
    ///     answered with, or <see langword="null"/> when the post failed.
    /// </returns>
    private async Task<(int? id, string status)?> PostArrCommandAsync(ArrRescanTarget target, object? command = null, string what = "rescan")
    {
        var http     = _httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(10);

        var req = new HttpRequestMessage(HttpMethod.Post, $"{target.Arr.BaseUrl.TrimEnd('/')}/api/{target.ApiVersion}/command")
        {
            Content = new StringContent(JsonSerializer.Serialize(command ?? target.Command), Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("X-Api-Key", target.Arr.ApiKey);
        using var resp = await http.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
        {
            Log.Warning($"{target.Flavor} {what} of '{target.Scope}' failed: HTTP {(int)resp.StatusCode}");
            return null;
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        int? id    = doc.RootElement.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var i) ? i : null;
        var status = doc.RootElement.TryGetProperty("status", out var stEl) ? stEl.GetString() ?? "" : "";
        Log.Information($"{target.Flavor}: {what} of '{target.Scope}' requested (command {id?.ToString() ?? "without id"}, {status})");
        return (id, status);
    }

    /// <summary>
    ///     Polls an Arr command until it leaves <c>queued</c>/<c>started</c> or <see cref="_arrCommandWaitLimit"/> passes.
    ///     Three failed reads in a row end the wait.
    /// </summary>
    /// <returns> The last status read, lower-cased (<c>queued</c>/<c>started</c> on a timeout), or <see langword="null"/> when unreadable. </returns>
    private async Task<string?> WaitForArrCommandAsync(ArrRescanTarget target, int commandId)
    {
        var baseUrl  = target.Arr.BaseUrl.TrimEnd('/');
        var deadline = DateTime.UtcNow + _arrCommandWaitLimit;

        string? status = null;
        var misses     = 0;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(ArrCommandPollInterval);
            status = await GetArrJsonStringAsync(target.Arr, $"{baseUrl}/api/{target.ApiVersion}/command/{commandId}", "status");
            if (status == null)
            {
                if (++misses < 3) continue; // transient read failure — ask again
            }
            else
            {
                misses = 0;                 // only failures in a row count
            }
            if (status is not ("queued" or "started")) break;
        }
        return status;
    }

    /// <summary>
    ///     Re-monitors the movie if Radarr's rescan, which ended with <paramref name="scanStatus"/>, unmonitored it. Only
    ///     called when the movie was monitored before the rescan.
    /// </summary>
    private async Task RestoreRadarrMonitoringAsync(ArrRescanTarget target, string? scanStatus)
    {
        var movieId  = target.RadarrMovieId!.Value;
        var baseUrl  = target.Arr.BaseUrl.TrimEnd('/');

        if (scanStatus is "queued" or "started")
        {
            Log.Warning($"Radarr: rescan of '{target.Scope}' still {scanStatus} after {_arrCommandWaitLimit.TotalMinutes:F0} min; " +
                        "not checking whether it unmonitored the movie");
            return;
        }

        if (await GetRadarrMonitoredAsync(target.Arr, movieId) != false) return;

        var http     = _httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(10);
        var req = new HttpRequestMessage(HttpMethod.Put, $"{baseUrl}/api/v3/movie/editor")
        {
            // The editor endpoint changes only the fields it is given.
            Content = new StringContent(JsonSerializer.Serialize(new { movieIds = new[] { movieId }, monitored = true }),
                                        Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("X-Api-Key", target.Arr.ApiKey);
        using var resp = await http.SendAsync(req);
        if (resp.IsSuccessStatusCode)
            Log.Information($"Radarr: re-monitored '{target.Scope}' after the rescan unmonitored it for the replaced file");
        else
            Log.Warning($"Radarr: could not re-monitor '{target.Scope}': HTTP {(int)resp.StatusCode}");
    }

    /// <summary>
    ///     Asks Sonarr or Radarr to rename the files Snacks replaced in <paramref name="target"/>'s series or movie with
    ///     its own naming format, after the rescan that read their new media details (a codec in the name then matches
    ///     the new file). Only the replaced files are renamed, never the rest of the series, and nothing is renamed while
    ///     the app's own renaming is off: its preview would then propose the original release names. Once the rename
    ///     has finished, <see cref="FileRenamed"/> is told where each file went.
    /// </summary>
    /// <param name="target">    The Sonarr series or Radarr movie that was rescanned. </param>
    /// <param name="originals"> The replaced originals, as Snacks knew them. </param>
    private async Task RenameReplacedAsync(ArrRescanTarget target, IReadOnlyList<string> originals)
    {
        try
        {
            var isSeries = target.Flavor == "Sonarr";
            var itemId   = target.ItemId!.Value;
            var baseUrl  = target.Arr.BaseUrl.TrimEnd('/');

            // The rescan re-reads a replaced file's codec and quality only with "Analyse video files" on (its default):
            // without that, a rename would name the new file after the old one's details.
            var media = await GetArrJsonAsync(target.Arr, $"{baseUrl}/api/v3/config/mediamanagement");
            if (media is not { } mediaConfig || !mediaConfig.TryGetProperty("enableMediaInfo", out var analyses)
                || analyses.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                Log.Warning($"{target.Flavor}: could not read its media management settings; not renaming the files replaced in '{target.Scope}'");
                return;
            }
            if (!analyses.GetBoolean())
            {
                Log.Information($"{target.Flavor}: Analyse video files is off in its Media Management settings, so its names can't follow " +
                                $"the new files; the files replaced in '{target.Scope}' keep their names");
                return;
            }

            var naming = await GetArrJsonAsync(target.Arr, $"{baseUrl}/api/v3/config/naming");
            var renameSetting = isSeries ? "renameEpisodes" : "renameMovies";
            if (naming is not { } config || !config.TryGetProperty(renameSetting, out var on) || on.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                Log.Warning($"{target.Flavor}: could not read its naming settings; not renaming the files replaced in '{target.Scope}'");
                return;
            }
            if (!on.GetBoolean())
            {
                Log.Information($"{target.Flavor}: {(isSeries ? "Rename Episodes" : "Rename Movies")} is off in its Media Management settings; " +
                                $"the files replaced in '{target.Scope}' keep their names");
                return;
            }

            var preview = await GetArrJsonAsync(target.Arr, $"{baseUrl}/api/v3/rename?{(isSeries ? "seriesId" : "movieId")}={itemId}");
            if (preview is not { ValueKind: JsonValueKind.Array } entries)
            {
                Log.Warning($"{target.Flavor}: could not read its rename preview for '{target.Scope}'; not renaming");
                return;
            }

            var fileIdName = isSeries ? "episodeFileId" : "movieFileId";
            var renames    = new List<(int FileId, string Original, string Placed, string Renamed, string From, string To)>();
            foreach (var entry in entries.EnumerateArray())
            {
                if (!entry.TryGetProperty(fileIdName, out var idEl) || !idEl.TryGetInt32(out var fileId)) continue;
                var from = entry.TryGetProperty("existingPath", out var e) ? e.GetString() : null;
                var to   = entry.TryGetProperty("newPath", out var n) ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)) continue;
                foreach (var original in originals)
                {
                    if (RenamedSnacksPath(original, from, to) is not { } renamed) continue;
                    var placed = Path.ChangeExtension(original, Path.GetExtension(from));
                    renames.Add((fileId, original, placed, renamed, from, to));
                    break;
                }
            }

            if (renames.Count == 0)
            {
                Log.Information($"{target.Flavor}: the files replaced in '{target.Scope}' already have the names it gives them");
                return;
            }

            var fileIds = renames.Select(r => r.FileId).Distinct().ToArray();
            object command = isSeries
                ? new { name = "RenameFiles", seriesId = itemId, files = fileIds }
                : new { name = "RenameFiles", movieId  = itemId, files = fileIds };
            using var writing = BeginRename?.Invoke(renames.SelectMany(r => new[] { r.Placed, r.Renamed }).ToArray());
            var posted = await PostArrCommandAsync(target, command, "rename");
            if (posted?.id is not int commandId) return;

            var status = await WaitForArrCommandAsync(target, commandId);
            if (status != "completed")
            {
                Log.Warning($"{target.Flavor}: rename in '{target.Scope}' ended {status ?? "unread"}; Snacks keeps its records of those files as they were");
                return;
            }

            foreach (var r in renames)
            {
                Log.Information($"{target.Flavor}: renamed '{r.From}' to '{r.To}' in '{target.Scope}'");
                if (FileRenamed is { } renamed) await renamed(r.Original, r.Placed, r.Renamed);
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"{target.Flavor} rename error for '{target.Scope}': {ex.Message}");
        }
    }

    /// <summary>
    ///     Where a file Snacks replaced lands after an Arr rename, as Snacks sees it; <see langword="null"/> when the
    ///     rename preview entry is not that file. The entry's paths are relative to the series or movie folder:
    ///     <paramref name="existingRelative"/> must name the original's file stem (the replacement keeps it, whatever its
    ///     extension) and the folders above it within that folder (<c>Season 01</c>), and <paramref name="newRelative"/>
    ///     is then laid onto the series or movie folder as Snacks sees it.
    /// </summary>
    /// <param name="snacksOriginal">   The replaced original's path, as Snacks knew it. </param>
    /// <param name="existingRelative"> The preview's <c>existingPath</c>, either separator. </param>
    /// <param name="newRelative">      The preview's <c>newPath</c>, either separator. </param>
    internal static string? RenamedSnacksPath(string snacksOriginal, string existingRelative, string newRelative)
    {
        static string[] Segments(string relative) => relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);

        var existing = Segments(existingRelative);
        var renamed  = Segments(newRelative);
        if (existing.Length == 0 || renamed.Length == 0 || renamed.Any(s => s is "." or "..")) return null;
        if (!string.Equals(Path.GetFileNameWithoutExtension(existing[^1]), Path.GetFileNameWithoutExtension(snacksOriginal),
                           StringComparison.OrdinalIgnoreCase))
            return null;

        var folder = Path.GetDirectoryName(snacksOriginal);
        for (var i = existing.Length - 2; i >= 0; i--)
        {
            if (folder == null || !string.Equals(Path.GetFileName(folder), existing[i], StringComparison.OrdinalIgnoreCase)) return null;
            folder = Path.GetDirectoryName(folder);
        }
        return folder == null ? null : Path.Combine([folder, .. renamed]);
    }

    /// <summary> GETs <paramref name="url"/> as JSON; <see langword="null"/> on failure. </summary>
    private async Task<JsonElement?> GetArrJsonAsync(ArrIntegration arr, string url)
    {
        try
        {
            var http     = _httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("X-Api-Key", arr.ApiKey);
            using var resp = await http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Reads a Radarr movie's monitored flag; <see langword="null"/> when it can't be read,
    ///     so a failed read skips the monitoring guard instead of the rescan.
    /// </summary>
    private async Task<bool?> GetRadarrMonitoredAsync(ArrIntegration arr, int movieId)
    {
        try
        {
            var http     = _httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            var req = new HttpRequestMessage(HttpMethod.Get, $"{arr.BaseUrl.TrimEnd('/')}/api/v3/movie/{movieId}");
            req.Headers.TryAddWithoutValidation("X-Api-Key", arr.ApiKey);
            using var resp = await http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return doc.RootElement.TryGetProperty("monitored", out var m) && m.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? m.GetBoolean()
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary> GETs <paramref name="url"/> and returns a top-level string property, lower-cased; <see langword="null"/> on failure. </summary>
    private async Task<string?> GetArrJsonStringAsync(ArrIntegration arr, string url, string property)
    {
        try
        {
            var http     = _httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("X-Api-Key", arr.ApiKey);
            using var resp = await http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return doc.RootElement.TryGetProperty(property, out var v) ? v.GetString()?.ToLowerInvariant() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Returns Lidarr's root folders, cached for <see cref="_rootCacheTtl"/>. Empty list on
    ///     failure (the caller then skips the rescan).
    /// </summary>
    private async Task<IReadOnlyList<LibraryRoot>> GetLidarrRootsAsync(HttpClient http, string baseUrl, string apiKey)
    {
        var cacheKey = baseUrl + "|" + apiKey;
        lock (_rootsLock)
        {
            if (_lidarrRootsCache.TryGetValue(cacheKey, out var entry) && entry.expires > DateTime.UtcNow)
                return entry.roots;
        }

        IReadOnlyList<LibraryRoot> fetched = Array.Empty<LibraryRoot>();
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/api/v1/rootfolder");
            req.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
            using var resp = await http.SendAsync(req);
            if (resp.IsSuccessStatusCode)
                fetched = ParseLidarrRoots(await resp.Content.ReadAsStringAsync());
            else
                Log.Warning($"Lidarr root folder lookup failed: HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            Log.Warning($"Lidarr root folder lookup error: {ex.Message}");
        }

        lock (_rootsLock)
        {
            _lidarrRootsCache[cacheKey] = (DateTime.UtcNow + _rootCacheTtl, fetched);
        }
        return fetched;
    }

    /// <summary> Flattens the <c>/api/v1/rootfolder</c> array into one <see cref="LibraryRoot"/> per root. </summary>
    private static IReadOnlyList<LibraryRoot> ParseLidarrRoots(string json)
    {
        var list = new List<LibraryRoot>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

            foreach (var root in doc.RootElement.EnumerateArray())
            {
                var id = root.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
                if (root.TryGetProperty("path", out var p) && p.GetString() is { Length: > 0 } path)
                    list.Add(new LibraryRoot(id, path));
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"Lidarr root folder parse error: {ex.Message}");
        }
        return list;
    }

    /// <summary>
    ///     Parent of a remote server's path, kept in that server's own separator style.
    ///     <see cref="Path.GetDirectoryName(string?)"/> applies Snacks' host rules instead: on
    ///     Windows it rewrites <c>/</c> to <c>\</c> (a Linux Plex answers 200 and scans a folder
    ///     that doesn't exist), and on Linux it finds no parent in a <c>\</c> path at all.
    /// </summary>
    private static string? ParentDirectory(string path)
    {
        var cut = path.TrimEnd('/', '\\').LastIndexOfAny(['/', '\\']);
        return cut > 0 ? path[..cut] : null;
    }

    /******************************************************************
     *  Original-Language Lookups
     ******************************************************************/

    /// <summary> One Sonarr series or Radarr movie: its id, its folder as the Arr sees it, and its original language when reported. </summary>
    private sealed record ArrCatalogEntry(int Id, string Path, string? Lang);

    // Sonarr series / Radarr movie catalogue per (provider, baseUrl+key). Shared by the
    // original-language lookup and the post-replacement rescans.
    private readonly Dictionary<string, (DateTime expires, IReadOnlyList<ArrCatalogEntry> entries)> _arrCatalogCache = new();
    private (string token, DateTime expires)? _tvdbToken;
    private readonly object _tvdbLock = new();

    /// <summary>
    ///     Resolves the original language of a media file (ISO 639-1, 2-letter).
    ///     Provider can be <c>"None"</c>, <c>"Auto"</c>, <c>"Sonarr"</c>, <c>"Radarr"</c>,
    ///     <c>"TVDB"</c>, or <c>"TMDb"</c>. Returns <c>null</c> on any failure; callers
    ///     are expected to proceed with the configured keep-list unchanged in that case.
    /// </summary>
    public async Task<string?> LookupOriginalLanguageAsync(string filePath, string provider, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        if (string.IsNullOrWhiteSpace(provider) || provider.Equals("None", StringComparison.OrdinalIgnoreCase)) return null;

        var kind = MediaTypeDetector.Classify(filePath);

        IntegrationConfig cfg;
        lock (_lock) cfg = _config;

        // "Auto": prefer a configured Arr instance for the media kind, then TVDB (TV) or TMDb.
        if (provider.Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            provider = kind == MediaTypeDetector.MediaKind.Tv
                ? (cfg.Sonarr.Enabled ? "Sonarr"
                    : cfg.Tvdb.Enabled  ? "TVDB"
                    : cfg.Tmdb.Enabled  ? "TMDb" : "None")
                : (cfg.Radarr.Enabled ? "Radarr"
                    : cfg.Tmdb.Enabled  ? "TMDb" : "None");
            if (provider == "None") return null;
        }

        try
        {
            return provider.ToLowerInvariant() switch
            {
                "sonarr" when kind == MediaTypeDetector.MediaKind.Tv    => await LookupArrLangAsync(filePath, cfg.Sonarr, isSeries: true,  ct),
                "radarr" when kind == MediaTypeDetector.MediaKind.Movie => await LookupArrLangAsync(filePath, cfg.Radarr, isSeries: false, ct),
                "tvdb"   when kind == MediaTypeDetector.MediaKind.Tv    => await LookupTvdbLangAsync(filePath, cfg.Tvdb, ct),
                "tmdb"                                                  => await LookupTmdbLangAsync(filePath, cfg.Tmdb, kind, ct),
                _                                                       => null,
            };
        }
        // Rethrow only genuine caller cancellation. HttpClient timeouts surface as
        // TaskCanceledException (an OCE) even when the caller passed
        // CancellationToken.None — those must degrade to null like any other
        // lookup failure, not unwind the dispatcher.
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Log.Warning($"Original-language lookup error ({provider}): {ex.Message}");
            return null;
        }
    }

    private async Task<string?> LookupArrLangAsync(string filePath, ArrIntegration arr, bool isSeries, CancellationToken ct)
    {
        if (!arr.Enabled || string.IsNullOrWhiteSpace(arr.BaseUrl) || string.IsNullOrWhiteSpace(arr.ApiKey))
            return null;

        var cached = (await GetArrCatalogAsync(arr, isSeries, ct))
            .Where(e => !string.IsNullOrEmpty(e.Lang))
            .Select(e => (path: e.Path, lang: e.Lang!))
            .ToList();

        // Longest-prefix match so nested series roots pick the deepest entry.
        var norm  = filePath.Replace('\\', '/');
        var hit   = cached
            .Where(e => norm.StartsWith(e.path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.path.Length)
            .FirstOrDefault();

        // Fallback: Radarr/Sonarr often run in containers or on a different host, so their
        // stored paths (e.g. "/movies/TRON - Legacy (2010)") won't prefix the local path
        // (e.g. "D:\Media\Movies\TRON - Legacy (2010).mkv"). When prefix matching misses,
        // compare by the movie/series folder name — it's part of the Arr naming convention
        // ("Title (year)") and collides rarely in practice.
        if (string.IsNullOrEmpty(hit.lang))
        {
            // Only the file name loses its extension (the flat "Movies/Title (year).mkv"
            // layout above); directory names are compared whole — a dot in "Mr. Robot (2015)"
            // isn't an extension.
            var parts          = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var sourceSegments = parts.SkipLast(1)
                .Append(parts.Length > 0 ? Path.GetFileNameWithoutExtension(parts[^1]) : "")
                .Where(s => !string.IsNullOrEmpty(s))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            hit = cached
                .Select(e => (e.path, e.lang,
                              folder: Path.GetFileName(e.path.Replace('\\', '/').TrimEnd('/')) ?? ""))
                .Where(e => e.folder.Length > 0 && sourceSegments.Contains(e.folder))
                .OrderByDescending(e => e.folder.Length)
                .Select(e => (e.path, e.lang))
                .FirstOrDefault();
        }

        return string.IsNullOrEmpty(hit.lang) ? null : LanguageMatcher.ToTwoLetter(hit.lang);
    }

    /// <summary>
    ///     Returns the Sonarr series or Radarr movie catalogue, cached for <see cref="_rootCacheTtl"/>.
    ///     A failed fetch yields an empty, negative-cached list; genuine caller cancellation propagates.
    /// </summary>
    private async Task<IReadOnlyList<ArrCatalogEntry>> GetArrCatalogAsync(ArrIntegration arr, bool isSeries, CancellationToken ct)
    {
        var cacheKey = (isSeries ? "sonarr|" : "radarr|") + arr.BaseUrl + "|" + arr.ApiKey;
        lock (_rootsLock)
        {
            if (_arrCatalogCache.TryGetValue(cacheKey, out var entry) && entry.expires > DateTime.UtcNow)
                return entry.entries;
        }

        try
        {
            var http     = _httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(15);
            var baseUrl  = arr.BaseUrl.TrimEnd('/');
            var url      = baseUrl + (isSeries ? "/api/v3/series" : "/api/v3/movie");
            var req      = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("X-Api-Key", arr.ApiKey);
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return CacheArrFailure(cacheKey, isSeries, $"HTTP {(int)resp.StatusCode}");
            var json = await resp.Content.ReadAsStringAsync(ct);

            var list = new List<ArrCatalogEntry>();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var path = item.TryGetProperty("path", out var pEl) ? pEl.GetString() : null;
                    if (string.IsNullOrEmpty(path)) continue;
                    var id = item.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var i) ? i : 0;

                    string? lang = null;
                    if (item.TryGetProperty("originalLanguage", out var ol))
                    {
                        if (ol.ValueKind == JsonValueKind.Object && ol.TryGetProperty("name", out var nEl))
                            lang = nEl.GetString();
                        else if (ol.ValueKind == JsonValueKind.String)
                            lang = ol.GetString();
                    }
                    list.Add(new ArrCatalogEntry(id, path!, string.IsNullOrEmpty(lang) ? null : lang));
                }
            }
            lock (_rootsLock)
            {
                _arrCatalogCache[cacheKey] = (DateTime.UtcNow + _rootCacheTtl, list);
            }
            return list;
        }
        // Genuine caller cancellation propagates; a timeout (also an OCE when the
        // token isn't cancelled), connection failure, or malformed payload is
        // negative-cached so a struggling Arr instance isn't re-fetched on every
        // dispatch of a busy queue.
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            return CacheArrFailure(cacheKey, isSeries, ex.Message);
        }
    }

    /// <summary>
    ///     Negative-caches a failed Arr catalogue fetch: an empty list under the short
    ///     failure TTL makes every lookup and rescan miss (lookups then fall back to the
    ///     configured keep lists) without re-hitting the endpoint per dispatch.
    ///     A config save clears the cache, so credential/URL fixes apply immediately.
    /// </summary>
    private IReadOnlyList<ArrCatalogEntry> CacheArrFailure(string cacheKey, bool isSeries, string reason)
    {
        Log.Warning($"{(isSeries ? "Sonarr" : "Radarr")} catalogue fetch failed ({reason}) — " +
                    $"suppressing original-language lookups and rescans for {_arrFailureCacheTtl.TotalMinutes:F0} min");
        lock (_rootsLock)
        {
            _arrCatalogCache[cacheKey] = (DateTime.UtcNow + _arrFailureCacheTtl, Array.Empty<ArrCatalogEntry>());
        }
        return Array.Empty<ArrCatalogEntry>();
    }

    /// <summary>
    ///     The built-in TMDB token the original-language lookup and the TMDb test fall back to;
    ///     <see langword="null"/> = <see cref="TmdbBuiltInCredential.Token"/>.
    ///     Tests set a stand-in so they never send Snacks' real token.
    /// </summary>
    internal string? TmdbBuiltInToken { get; set; }

    /// <summary>
    ///     A TMDB GET with the resolved credential: the user's v3 key in <c>api_key</c>, or a v4 token (the user's or
    ///     Snacks' built-in one) as <c>Authorization: Bearer</c>. <paramref name="pathAndQuery"/> carries no credential.
    /// </summary>
    private static HttpRequestMessage TmdbRequest(string pathAndQuery, TmdbCredential credential)
    {
        var url = "https://api.themoviedb.org" + pathAndQuery
                + (credential.IsV3Key ? (pathAndQuery.Contains('?') ? "&" : "?") + "api_key=" + Uri.EscapeDataString(credential.Secret) : "");
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!credential.IsV3Key)
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", credential.Secret);
        return request;
    }

    private async Task<string?> LookupTmdbLangAsync(string filePath, TmdbIntegration tmdb, MediaTypeDetector.MediaKind kind, CancellationToken ct)
    {
        // The lookup switch keeps its meaning; the key is optional (Snacks' built-in token otherwise).
        if (!tmdb.Enabled) return null;
        var credential = TmdbCredential.Resolve(tmdb, TmdbBuiltInToken);
        if (credential == null) return null;

        string query, searchPath;
        int? year;
        if (kind == MediaTypeDetector.MediaKind.Movie)
        {
            (query, year) = MediaTypeDetector.ExtractMovieTitle(filePath);
            searchPath = "/3/search/movie";
        }
        else
        {
            query = MediaTypeDetector.ExtractSeriesTitle(filePath);
            year  = null;
            searchPath = "/3/search/tv";
        }
        if (string.IsNullOrWhiteSpace(query)) return null;

        var http     = _httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(10);
        using var request = TmdbRequest($"{searchPath}?query={Uri.EscapeDataString(query)}" + (year.HasValue ? $"&year={year.Value}" : ""), credential);
        using var resp = await http.SendAsync(request, ct);
        if (!resp.IsSuccessStatusCode) return null;
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results)
         || results.ValueKind != JsonValueKind.Array) return null;

        var first = results.EnumerateArray().FirstOrDefault();
        if (first.ValueKind != JsonValueKind.Object) return null;
        if (!first.TryGetProperty("original_language", out var olEl)) return null;
        return LanguageMatcher.ToTwoLetter(olEl.GetString());
    }

    private async Task<string?> LookupTvdbLangAsync(string filePath, TvdbIntegration cfg, CancellationToken ct)
    {
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.ApiKey)) return null;

        var token = await GetTvdbTokenAsync(cfg, ct);
        if (string.IsNullOrEmpty(token)) return null;

        var query = MediaTypeDetector.ExtractSeriesTitle(filePath);
        if (string.IsNullOrWhiteSpace(query)) return null;

        var http     = _httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(10);
        var url = $"https://api4.thetvdb.com/v4/search?query={Uri.EscapeDataString(query)}&type=series";
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            lock (_tvdbLock) _tvdbToken = null;
            return null;
        }
        if (!resp.IsSuccessStatusCode) return null;
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return null;

        var first = data.EnumerateArray().FirstOrDefault();
        if (first.ValueKind != JsonValueKind.Object) return null;
        string? lang = first.TryGetProperty("primary_language", out var plEl) ? plEl.GetString() : null;
        if (string.IsNullOrEmpty(lang) && first.TryGetProperty("originalLanguage", out var olEl))
            lang = olEl.GetString();
        return LanguageMatcher.ToTwoLetter(lang);
    }

    private async Task<string?> GetTvdbTokenAsync(TvdbIntegration cfg, CancellationToken ct)
    {
        lock (_tvdbLock)
        {
            if (_tvdbToken is { } t && t.expires > DateTime.UtcNow.AddMinutes(5))
                return t.token;
        }

        var http     = _httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(10);
        var body = System.Text.Json.JsonSerializer.Serialize(new
        {
            apikey = cfg.ApiKey,
            pin    = cfg.Pin ?? "",
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api4.thetvdb.com/v4/login")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data)
         || !data.TryGetProperty("token", out var tokEl)) return null;

        var token = tokEl.GetString();
        if (string.IsNullOrEmpty(token)) return null;
        lock (_tvdbLock) _tvdbToken = (token, DateTime.UtcNow.AddDays(30));
        return token;
    }

    /// <summary>
    ///     Probes TMDb with the key or token from the form (v3 key or v4 token), or with Snacks' built-in token when
    ///     the field is empty. The answer never contains the credential.
    /// </summary>
    public async Task<(bool ok, string message)> TestTmdbAsync(string apiKey)
    {
        var credential = TmdbCredential.Resolve(new TmdbIntegration { ApiKey = apiKey ?? "" }, TmdbBuiltInToken);
        if (credential == null)
            return (false, string.IsNullOrWhiteSpace(apiKey) ? "No built-in TMDb key is available; enter your own." : "The key contains characters a key can't have.");
        try
        {
            var http = _httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            using var request = TmdbRequest("/3/configuration", credential);
            using var resp = await http.SendAsync(request);
            if (resp.IsSuccessStatusCode)
                return (true, credential.IsBuiltIn ? "TMDb connection OK (Snacks' built-in key)" : "TMDb connection OK");
            return (false, credential.IsBuiltIn && (int)resp.StatusCode is 401 or 403
                ? TmdbBuiltInCredential.RejectedMessage
                : $"HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            return (false, ex is TaskCanceledException ? "TMDb did not answer in time." : "Could not reach TMDb.");
        }
    }

    /// <summary> Probes TVDB login with the configured key (and optional PIN). </summary>
    public async Task<(bool ok, string message)> TestTvdbAsync(string apiKey, string? pin)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return (false, "API key required");
        try
        {
            var http = _httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            var body = System.Text.Json.JsonSerializer.Serialize(new { apikey = apiKey, pin = pin ?? "" });
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api4.thetvdb.com/v4/login")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            using var resp = await http.SendAsync(req);
            return resp.IsSuccessStatusCode ? (true, "TVDB connection OK") : (false, $"HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
