using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Xml.Linq;
using Snacks.Models;
using Snacks.Services;

namespace Snacks.MediaServer.WatchImport;

/// <summary>
///     The transcoder's Plex and Jellyfin connections (Settings → Connections) as the watch-history import reads them: the
///     import never stores a credential of its own, and never writes these.
/// </summary>
public interface IWatchSourceIntegrations
{
    /// <summary> The Plex connection (base URL, owner token, switch). </summary>
    MediaServerIntegration Plex { get; }

    /// <summary> The Jellyfin connection (base URL, API key, switch). </summary>
    MediaServerIntegration Jellyfin { get; }

    /// <summary> Plex's video library folders, as Plex sees them. </summary>
    /// <param name="plex"> The connection. </param>
    Task<IReadOnlyList<string>> PlexRootsAsync(MediaServerIntegration plex);

    /// <summary> Jellyfin's video library folders, as it sees them. </summary>
    /// <param name="jellyfin"> The connection. </param>
    Task<IReadOnlyList<string>> JellyfinRootsAsync(MediaServerIntegration jellyfin);
}

/// <summary> <see cref="IWatchSourceIntegrations"/> over the transcoder's <see cref="IntegrationService"/> (live, env overrides applied). </summary>
/// <param name="integrations"> The transcoder's integration service. </param>
public sealed class TranscoderWatchSourceIntegrations(IntegrationService integrations) : IWatchSourceIntegrations
{
    /// <inheritdoc/>
    public MediaServerIntegration Plex => integrations.GetConfig().Plex ?? new MediaServerIntegration();

    /// <inheritdoc/>
    public MediaServerIntegration Jellyfin => integrations.GetConfig().Jellyfin ?? new MediaServerIntegration();

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> PlexRootsAsync(MediaServerIntegration plex) => integrations.PlexVideoRootsAsync(plex.BaseUrl, plex.Token);

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> JellyfinRootsAsync(MediaServerIntegration jellyfin) => integrations.JellyfinVideoRootsAsync(jellyfin.BaseUrl, jellyfin.Token);
}

/// <summary> A server watch history is read from. </summary>
public interface IWatchSource
{
    /// <summary> Which. </summary>
    WatchSourceKind Kind { get; }

    /// <summary> Whether its integration is on and has a base URL and a token or key. </summary>
    bool Configured { get; }

    /// <summary> The server's identity (Plex machine identifier, Jellyfin server id): mappings belong to one server. </summary>
    /// <param name="cancellationToken"> Cancellation. </param>
    Task<string> ServerIdAsync(CancellationToken cancellationToken);

    /// <summary> The server's users. </summary>
    /// <param name="cancellationToken"> Cancellation. </param>
    Task<IReadOnlyList<WatchSourceUser>> UsersAsync(CancellationToken cancellationToken);

    /// <summary> A user's watched and in-progress movies and episodes. </summary>
    /// <param name="userId"> <see cref="WatchSourceUser.Id"/>. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    Task<SourceHistory> HistoryAsync(string userId, CancellationToken cancellationToken);
}

/// <summary>
///     Plex: the owner through the integration's token; every other account (Plex Home and friends) through the server access token
///     plex.tv gives the owner for each account the server is shared with (<c>/api/servers/{machine}/shared_servers</c>, the route
///     python-plexapi's <c>switchUser</c> uses). An account without such a share cannot be read and is listed as such. The owner's
///     token goes to plex.tv only for those two lookups (the owner's own name, the shared accounts and their tokens); tokens are kept
///     in memory, never stored, logged or answered.
/// </summary>
public sealed class PlexWatchSource : IWatchSource
{
    /// <summary> The owner's stable user id (plex.tv's account list holds the other accounts). </summary>
    public const string OwnerId = "owner";

    /// <summary> Items per page of a library listing. </summary>
    public const int PageSize = 500;

    // plex.tv's v2 API wants a client identifier: a fixed, generic one that names no install.
    private const string ClientIdentifier = "snacks-media-server";

    private readonly IHttpClientFactory _http;
    private readonly IWatchSourceIntegrations _integrations;
    private readonly ConcurrentDictionary<string, string> _tokens = new(StringComparer.Ordinal);

    /// <summary> Creates the source (DI). </summary>
    /// <param name="http"> HTTP clients. </param>
    /// <param name="integrations"> The Plex connection. </param>
    public PlexWatchSource(IHttpClientFactory http, IWatchSourceIntegrations integrations)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(integrations);
        _http         = http;
        _integrations = integrations;
    }

    /// <summary> Test seam: plex.tv's base URL. </summary>
    internal string PlexTv { get; init; } = "https://plex.tv";

    /// <inheritdoc/>
    public WatchSourceKind Kind => WatchSourceKind.Plex;

    private MediaServerIntegration Connection => _integrations.Plex;

    private string BaseUrl => Connection.BaseUrl.Trim().TrimEnd('/');

    /// <inheritdoc/>
    public bool Configured => Connection is { Enabled: true } c && !string.IsNullOrWhiteSpace(c.BaseUrl) && !string.IsNullOrWhiteSpace(c.Token);

    /// <inheritdoc/>
    public async Task<string> ServerIdAsync(CancellationToken cancellationToken)
    {
        RequireConfigured();
        using var doc = await GetJsonAsync($"{BaseUrl}/identity", Connection.Token, cancellationToken).ConfigureAwait(false);
        return doc.RootElement.TryGetProperty("MediaContainer", out var container) && Str(container, "machineIdentifier") is { Length: > 0 } id
            ? id
            : throw new WatchSourceException("Plex did not say which server it is.");
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WatchSourceUser>> UsersAsync(CancellationToken cancellationToken)
    {
        var machine = await ServerIdAsync(cancellationToken).ConfigureAwait(false);
        var users = new List<WatchSourceUser>();

        // The owner (the integration's token). Its name comes from plex.tv; the server works without it.
        var ownerName = "Server owner";
        string? ownerEmail = null;
        try
        {
            using var me = await GetJsonAsync($"{PlexTv}/api/v2/user", Connection.Token, cancellationToken, plexTv: true).ConfigureAwait(false);
            ownerName  = Str(me.RootElement, "title") ?? Str(me.RootElement, "username") ?? ownerName;
            ownerEmail = Str(me.RootElement, "email");
        }
        catch (WatchSourceException) { /* plex.tv unreachable: the owner is still listed */ }
        users.Add(new WatchSourceUser(OwnerId, ownerName, ownerEmail, Owner: true, Importable: true));

        // Every other account, and the access token plex.tv gives the owner for each one this server is shared with.
        var accounts = await GetXmlAsync($"{PlexTv}/api/users/", cancellationToken).ConfigureAwait(false);
        var shares   = await GetXmlAsync($"{PlexTv}/api/servers/{Uri.EscapeDataString(machine)}/shared_servers", cancellationToken).ConfigureAwait(false);
        var tokens   = ParseSharedTokens(shares);
        _tokens.Clear();
        foreach (var (id, token) in tokens) _tokens[id] = token;
        foreach (var account in ParseAccounts(accounts))
        {
            var readable = tokens.ContainsKey(account.Id);
            users.Add(account with
            {
                Importable = readable,
                Note = readable ? null : account.Owner ? null : "This server is not shared with this account in Plex, so its history cannot be read.",
            });
        }
        return users;
    }

    /// <inheritdoc/>
    public async Task<SourceHistory> HistoryAsync(string userId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        var machine = await ServerIdAsync(cancellationToken).ConfigureAwait(false);
        string token;
        if (userId == OwnerId) token = Connection.Token;
        else
        {
            if (!_tokens.ContainsKey(userId)) await UsersAsync(cancellationToken).ConfigureAwait(false);
            token = _tokens.TryGetValue(userId, out var shared) ? shared : throw new WatchSourceException("This Plex account's history cannot be read (the server is not shared with it).");
        }

        var titles = new List<SourceTitle>();
        using var sections = await GetJsonAsync($"{BaseUrl}/library/sections", token, cancellationToken).ConfigureAwait(false);
        foreach (var section in Array(Container(sections.RootElement), "Directory"))
        {
            var key = Str(section, "key");
            var type = Str(section, "type");
            if (string.IsNullOrEmpty(key)) continue;
            if (type == "movie")
            {
                await foreach (var item in PagesAsync($"{BaseUrl}/library/sections/{Uri.EscapeDataString(key)}/all?type=1&includeGuids=1", token, cancellationToken).ConfigureAwait(false))
                    if (ParseItem(item, SourceTitleKind.Movie, null) is { } title) titles.Add(title);
            }
            else if (type == "show")
            {
                var shows = new Dictionary<string, Ids>(StringComparer.Ordinal);
                await foreach (var show in PagesAsync($"{BaseUrl}/library/sections/{Uri.EscapeDataString(key)}/all?type=2&includeGuids=1", token, cancellationToken).ConfigureAwait(false))
                    if (Str(show, "ratingKey") is { Length: > 0 } ratingKey) shows[ratingKey] = GuidsOf(show);
                await foreach (var item in PagesAsync($"{BaseUrl}/library/sections/{Uri.EscapeDataString(key)}/all?type=4&includeGuids=1", token, cancellationToken).ConfigureAwait(false))
                {
                    var showIds = Str(item, "grandparentRatingKey") is { } parent && shows.TryGetValue(parent, out var ids) ? ids : null;
                    if (ParseItem(item, SourceTitleKind.Episode, showIds) is { } title) titles.Add(title);
                }
            }
        }
        var roots = await _integrations.PlexRootsAsync(Connection).ConfigureAwait(false);
        return new SourceHistory(machine, roots, titles);
    }

    /******************************************************************
     *  Parsing (internal: unit-tested with recorded shapes)
     ******************************************************************/

    /// <summary> Provider ids of a Plex item (<c>Guid</c>: <c>tmdb://…</c>, <c>imdb://…</c>, <c>tvdb://…</c>). </summary>
    internal sealed record Ids(int? Tmdb, string? Imdb, int? Tvdb);

    /// <summary> A movie or episode of a Plex listing, when watched or in progress for the token's account. </summary>
    internal static SourceTitle? ParseItem(JsonElement item, SourceTitleKind kind, Ids? show)
    {
        var views  = Int(item, "viewCount") ?? 0;
        var offset = Long(item, "viewOffset") ?? 0;
        if (views <= 0 && offset <= 0) return null;
        var ids = GuidsOf(item);
        var paths = new List<string>();
        foreach (var media in Array(item, "Media"))
            foreach (var part in Array(media, "Part"))
                if (Str(part, "file") is { Length: > 0 } file) paths.Add(file);
        DateTime? last = Long(item, "lastViewedAt") is { } seconds and > 0 ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : null;
        return new SourceTitle
        {
            Kind = kind, Title = Str(item, "title") ?? "", ShowTitle = kind == SourceTitleKind.Episode ? Str(item, "grandparentTitle") : null,
            Year = Int(item, "year"), Season = kind == SourceTitleKind.Episode ? Int(item, "parentIndex") : null,
            Episode = kind == SourceTitleKind.Episode ? Int(item, "index") : null, Paths = paths,
            TmdbId = ids.Tmdb, ImdbId = ids.Imdb, TvdbId = ids.Tvdb, ShowTmdbId = show?.Tmdb, ShowImdbId = show?.Imdb, ShowTvdbId = show?.Tvdb,
            Watched = views > 0, PlayCount = views, LastPlayedAt = last,
            PositionSeconds = views > 0 ? 0 : offset / 1000.0, DurationSeconds = Long(item, "duration") is { } ms and > 0 ? ms / 1000.0 : null,
        };
    }

    internal static Ids GuidsOf(JsonElement item)
    {
        int? tmdb = null, tvdb = null;
        string? imdb = null;
        foreach (var guid in Array(item, "Guid"))
        {
            var id = Str(guid, "id") ?? "";
            if (id.StartsWith("tmdb://", StringComparison.OrdinalIgnoreCase) && int.TryParse(id[7..], NumberStyles.None, CultureInfo.InvariantCulture, out var t)) tmdb ??= t;
            else if (id.StartsWith("tvdb://", StringComparison.OrdinalIgnoreCase) && int.TryParse(id[7..], NumberStyles.None, CultureInfo.InvariantCulture, out var v)) tvdb ??= v;
            else if (id.StartsWith("imdb://", StringComparison.OrdinalIgnoreCase) && id.Length > 7) imdb ??= id[7..];
        }
        return new Ids(tmdb, imdb, tvdb);
    }

    /// <summary> plex.tv's account list (<c>/api/users</c>: <c>User</c> elements). </summary>
    internal static List<WatchSourceUser> ParseAccounts(XDocument xml)
        => xml.Descendants("User")
              .Select(u => new WatchSourceUser((string?)u.Attribute("id") ?? "", (string?)u.Attribute("title") is { Length: > 0 } title ? title : (string?)u.Attribute("username") ?? "",
                                               (string?)u.Attribute("email") is { Length: > 0 } email ? email : null, Owner: false, Importable: false))
              .Where(u => u.Id.Length > 0 && u.Id != OwnerId).ToList();

    /// <summary> plex.tv's shares of a server (<c>/api/servers/{machine}/shared_servers</c>): account id → its access token. </summary>
    internal static Dictionary<string, string> ParseSharedTokens(XDocument xml)
    {
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var share in xml.Descendants().Where(e => e.Attribute("userID") != null && e.Attribute("accessToken") != null))
            if ((string?)share.Attribute("userID") is { Length: > 0 } id && (string?)share.Attribute("accessToken") is { Length: > 0 } token) tokens[id] = token;
        return tokens;
    }

    /******************************************************************
     *  HTTP
     ******************************************************************/

    private void RequireConfigured()
    {
        if (!Configured) throw new WatchSourceException("Plex is not set up: turn it on and enter its URL and token under Settings → Connections.");
    }

    private async IAsyncEnumerable<JsonElement> PagesAsync(string url, string token, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var start = 0; ; start += PageSize)
        {
            using var page = await GetJsonAsync($"{url}&X-Plex-Container-Start={start}&X-Plex-Container-Size={PageSize}", token, cancellationToken).ConfigureAwait(false);
            var container = Container(page.RootElement);
            var items = Array(container, "Metadata").ToList();
            foreach (var item in items) yield return item.Clone();
            var total = Int(container, "totalSize");
            if (items.Count < PageSize || (total is { } t && start + items.Count >= t)) yield break;
        }
    }

    private async Task<JsonDocument> GetJsonAsync(string url, string token, CancellationToken cancellationToken, bool plexTv = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("X-Plex-Token", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (plexTv) AddPlexTvHeaders(request);
        var body = await SendAsync(request, plexTv ? "plex.tv" : "Plex", cancellationToken).ConfigureAwait(false);
        try { return JsonDocument.Parse(body); }
        catch (JsonException ex) { throw new WatchSourceException((plexTv ? "plex.tv" : "Plex") + " answered with something that is not JSON.", ex); }
    }

    private async Task<XDocument> GetXmlAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("X-Plex-Token", Connection.Token);
        AddPlexTvHeaders(request);
        var body = await SendAsync(request, "plex.tv", cancellationToken).ConfigureAwait(false);
        try { return XDocument.Parse(body); }
        catch (System.Xml.XmlException ex) { throw new WatchSourceException("plex.tv answered with something that is not XML.", ex); }
    }

    private static void AddPlexTvHeaders(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("X-Plex-Client-Identifier", ClientIdentifier);
        request.Headers.TryAddWithoutValidation("X-Plex-Product", "Snacks");
    }

    private async Task<string> SendAsync(HttpRequestMessage request, string who, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.CreateClient().SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new WatchSourceException($"{who} refused the token (HTTP {(int)response.StatusCode}). Check the Plex token under Settings → Connections.");
            if (!response.IsSuccessStatusCode) throw new WatchSourceException($"{who} answered HTTP {(int)response.StatusCode}.");
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new WatchSourceException($"{who} could not be reached ({ex.Message}).", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new WatchSourceException($"{who} did not answer in time.", ex);
        }
    }

    private static JsonElement Container(JsonElement root) => root.TryGetProperty("MediaContainer", out var container) ? container : root;

    internal static IEnumerable<JsonElement> Array(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    internal static string? Str(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static int? Int(JsonElement element, string name) => Long(element, name) is { } value and >= int.MinValue and <= int.MaxValue ? (int)value : null;

    internal static long? Long(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        return value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }
}

/// <summary>
///     Jellyfin: every user through the integration's API key (an administrator's key reads any user's played and resumable items).
///     The key is kept in the integration, never stored, logged or answered.
/// </summary>
public sealed class JellyfinWatchSource : IWatchSource
{
    /// <summary> Items per page. </summary>
    public const int PageSize = 500;

    private readonly IHttpClientFactory _http;
    private readonly IWatchSourceIntegrations _integrations;
    private bool? _legacyItemsRoute;

    /// <summary> Creates the source (DI). </summary>
    /// <param name="http"> HTTP clients. </param>
    /// <param name="integrations"> The Jellyfin connection. </param>
    public JellyfinWatchSource(IHttpClientFactory http, IWatchSourceIntegrations integrations)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(integrations);
        _http         = http;
        _integrations = integrations;
    }

    /// <inheritdoc/>
    public WatchSourceKind Kind => WatchSourceKind.Jellyfin;

    private MediaServerIntegration Connection => _integrations.Jellyfin;

    private string BaseUrl => Connection.BaseUrl.Trim().TrimEnd('/');

    /// <inheritdoc/>
    public bool Configured => Connection is { Enabled: true } c && !string.IsNullOrWhiteSpace(c.BaseUrl) && !string.IsNullOrWhiteSpace(c.Token);

    /// <inheritdoc/>
    public async Task<string> ServerIdAsync(CancellationToken cancellationToken)
    {
        RequireConfigured();
        using var info = await GetJsonAsync($"{BaseUrl}/System/Info", cancellationToken).ConfigureAwait(false);
        return PlexWatchSource.Str(info.RootElement, "Id") is { Length: > 0 } id ? id : throw new WatchSourceException("Jellyfin did not say which server it is.");
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WatchSourceUser>> UsersAsync(CancellationToken cancellationToken)
    {
        RequireConfigured();
        using var users = await GetJsonAsync($"{BaseUrl}/Users", cancellationToken).ConfigureAwait(false);
        return ParseUsers(users.RootElement);
    }

    /// <inheritdoc/>
    public async Task<SourceHistory> HistoryAsync(string userId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        var server = await ServerIdAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<JsonElement>();
        foreach (var filter in new[] { "IsPlayed", "IsResumable" })
            await foreach (var item in ItemsAsync(userId, $"Recursive=true&IncludeItemTypes=Movie,Episode&Filters={filter}&Fields=Path,ProviderIds,MediaSources&EnableUserData=true",
                                                  cancellationToken).ConfigureAwait(false))
                items.Add(item);

        // The shows' provider ids, a hundred at a time.
        var seriesIds = items.Select(i => PlexWatchSource.Str(i, "SeriesId")).OfType<string>().Where(id => id.Length > 0).Distinct().ToList();
        var shows = new Dictionary<string, (int? Tmdb, string? Imdb, int? Tvdb)>(StringComparer.Ordinal);
        foreach (var chunk in seriesIds.Chunk(100))
            await foreach (var series in ItemsAsync(userId, $"Ids={Uri.EscapeDataString(string.Join(',', chunk))}&Fields=ProviderIds", cancellationToken).ConfigureAwait(false))
                if (PlexWatchSource.Str(series, "Id") is { Length: > 0 } id) shows[id] = ProviderIds(series);

        var titles = new List<SourceTitle>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (PlexWatchSource.Str(item, "Id") is { } id && !seen.Add(id)) continue;   // played and resumable at once: listed twice
            (int? Tmdb, string? Imdb, int? Tvdb)? series = null;
            if (PlexWatchSource.Str(item, "SeriesId") is { } sid && shows.TryGetValue(sid, out var ids)) series = ids;
            if (ParseItem(item, series) is { } title) titles.Add(title);
        }
        var roots = await _integrations.JellyfinRootsAsync(Connection).ConfigureAwait(false);
        return new SourceHistory(server, roots, titles);
    }

    /******************************************************************
     *  Parsing (internal: unit-tested with recorded shapes)
     ******************************************************************/

    /// <summary> <c>/Users</c>: id, name, administrator; a disabled user cannot be imported. </summary>
    internal static List<WatchSourceUser> ParseUsers(JsonElement users)
    {
        var list = new List<WatchSourceUser>();
        if (users.ValueKind != JsonValueKind.Array) return list;
        foreach (var user in users.EnumerateArray())
        {
            if (PlexWatchSource.Str(user, "Id") is not { Length: > 0 } id) continue;
            var policy = user.TryGetProperty("Policy", out var p) ? p : default;
            var admin = policy.ValueKind == JsonValueKind.Object && policy.TryGetProperty("IsAdministrator", out var a) && a.ValueKind == JsonValueKind.True;
            var disabled = policy.ValueKind == JsonValueKind.Object && policy.TryGetProperty("IsDisabled", out var d) && d.ValueKind == JsonValueKind.True;
            list.Add(new WatchSourceUser(id, PlexWatchSource.Str(user, "Name") ?? id, null, admin, !disabled, disabled ? "This user is disabled in Jellyfin." : null));
        }
        return list;
    }

    /// <summary> A movie or episode, when played or resumable for the user. </summary>
    internal static SourceTitle? ParseItem(JsonElement item, (int? Tmdb, string? Imdb, int? Tvdb)? series)
    {
        var kind = PlexWatchSource.Str(item, "Type") switch { "Movie" => SourceTitleKind.Movie, "Episode" => SourceTitleKind.Episode, _ => (SourceTitleKind?)null };
        if (kind is not { } k) return null;
        var data = item.TryGetProperty("UserData", out var u) && u.ValueKind == JsonValueKind.Object ? u : default;
        var played = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("Played", out var pl) && pl.ValueKind == JsonValueKind.True;
        var ticks = data.ValueKind == JsonValueKind.Object ? PlexWatchSource.Long(data, "PlaybackPositionTicks") ?? 0 : 0;
        if (!played && ticks <= 0) return null;
        var paths = new List<string>();
        if (PlexWatchSource.Str(item, "Path") is { Length: > 0 } path) paths.Add(path);
        foreach (var source in PlexWatchSource.Array(item, "MediaSources"))
            if (PlexWatchSource.Str(source, "Path") is { Length: > 0 } version && !paths.Contains(version)) paths.Add(version);
        var ids = ProviderIds(item);
        DateTime? last = data.ValueKind == JsonValueKind.Object && PlexWatchSource.Str(data, "LastPlayedDate") is { } text
                         && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at.UtcDateTime : null;
        var runtime = PlexWatchSource.Long(item, "RunTimeTicks");
        return new SourceTitle
        {
            Kind = k, Title = PlexWatchSource.Str(item, "Name") ?? "", ShowTitle = k == SourceTitleKind.Episode ? PlexWatchSource.Str(item, "SeriesName") : null,
            Year = PlexWatchSource.Int(item, "ProductionYear"), Season = k == SourceTitleKind.Episode ? PlexWatchSource.Int(item, "ParentIndexNumber") : null,
            Episode = k == SourceTitleKind.Episode ? PlexWatchSource.Int(item, "IndexNumber") : null, Paths = paths,
            TmdbId = ids.Tmdb, ImdbId = ids.Imdb, TvdbId = ids.Tvdb, ShowTmdbId = series?.Tmdb, ShowImdbId = series?.Imdb, ShowTvdbId = series?.Tvdb,
            Watched = played, PlayCount = Math.Max(played ? 1 : 0, data.ValueKind == JsonValueKind.Object ? PlexWatchSource.Int(data, "PlayCount") ?? 0 : 0),
            LastPlayedAt = last, PositionSeconds = played ? 0 : ticks / 10_000_000.0,
            DurationSeconds = runtime is > 0 ? runtime / 10_000_000.0 : null,
        };
    }

    internal static (int? Tmdb, string? Imdb, int? Tvdb) ProviderIds(JsonElement item)
    {
        if (!item.TryGetProperty("ProviderIds", out var ids) || ids.ValueKind != JsonValueKind.Object) return default;
        int? Number(string name) => PlexWatchSource.Str(ids, name) is { } text && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
        return (Number("Tmdb"), PlexWatchSource.Str(ids, "Imdb") is { Length: > 0 } imdb ? imdb : null, Number("Tvdb"));
    }

    /******************************************************************
     *  HTTP
     ******************************************************************/

    private void RequireConfigured()
    {
        if (!Configured) throw new WatchSourceException("Jellyfin is not set up: turn it on and enter its URL and API key under Settings → Connections.");
    }

    /// <summary>
    ///     A user's items, paged: <c>/Items?userId=</c> (Jellyfin 10.9+), else the older <c>/Users/{id}/Items</c> (remembered once
    ///     a server answered 404 to the first).
    /// </summary>
    private async IAsyncEnumerable<JsonElement> ItemsAsync(string userId, string query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var start = 0; ; start += PageSize)
        {
            var paging = $"{query}&StartIndex={start}&Limit={PageSize}";
            JsonDocument page;
            if (_legacyItemsRoute != true)
            {
                var (status, doc) = await TryGetJsonAsync($"{BaseUrl}/Items?userId={Uri.EscapeDataString(userId)}&{paging}", cancellationToken).ConfigureAwait(false);
                if (status == HttpStatusCode.NotFound && _legacyItemsRoute == null)
                {
                    _legacyItemsRoute = true;
                    page = await GetJsonAsync($"{BaseUrl}/Users/{Uri.EscapeDataString(userId)}/Items?{paging}", cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    page = doc ?? throw new WatchSourceException($"Jellyfin answered HTTP {(int)status}.");
                    _legacyItemsRoute ??= false;
                }
            }
            else page = await GetJsonAsync($"{BaseUrl}/Users/{Uri.EscapeDataString(userId)}/Items?{paging}", cancellationToken).ConfigureAwait(false);

            using (page)
            {
                var items = PlexWatchSource.Array(page.RootElement, "Items").ToList();
                foreach (var item in items) yield return item.Clone();
                var total = PlexWatchSource.Int(page.RootElement, "TotalRecordCount");
                if (items.Count < PageSize || (total is { } t && start + items.Count >= t)) yield break;
            }
        }
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        var (status, doc) = await TryGetJsonAsync(url, cancellationToken).ConfigureAwait(false);
        return doc ?? throw new WatchSourceException($"Jellyfin answered HTTP {(int)status}.");
    }

    private async Task<(HttpStatusCode Status, JsonDocument? Doc)> TryGetJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        IntegrationService.AuthorizeJellyfin(request, Connection.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            using var response = await _http.CreateClient().SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new WatchSourceException($"Jellyfin refused the API key (HTTP {(int)response.StatusCode}). Check it under Settings → Connections.");
            if (!response.IsSuccessStatusCode) return (response.StatusCode, null);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            try { return (response.StatusCode, JsonDocument.Parse(body)); }
            catch (JsonException ex) { throw new WatchSourceException("Jellyfin answered with something that is not JSON.", ex); }
        }
        catch (HttpRequestException ex)
        {
            throw new WatchSourceException($"Jellyfin could not be reached ({ex.Message}).", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new WatchSourceException("Jellyfin did not answer in time.", ex);
        }
    }
}
