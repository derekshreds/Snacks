namespace Snacks.Models;

/// <summary>
///     Third-party integration credentials. Serialized to integrations.json.
/// </summary>
public sealed class IntegrationConfig
{
    /// <summary> Plex Media Server integration settings. </summary>
    public MediaServerIntegration Plex { get; set; } = new();

    /// <summary> Jellyfin server integration settings. </summary>
    public MediaServerIntegration Jellyfin { get; set; } = new();

    /// <summary> Sonarr integration settings. </summary>
    public ArrIntegration Sonarr { get; set; } = new();

    /// <summary> Radarr integration settings. </summary>
    public ArrIntegration Radarr { get; set; } = new();

    /// <summary> Lidarr integration settings — album-folder rescans after a music encode replaces its original. </summary>
    public ArrIntegration Lidarr { get; set; } = new();

    /// <summary> TheTVDB v4 integration (project API key + optional user PIN). </summary>
    public TvdbIntegration Tvdb { get; set; } = new();

    /// <summary> TMDb v3 integration (read-only API key). </summary>
    public TmdbIntegration Tmdb { get; set; } = new();

    /// <summary> fanart.tv key for the media server's music artwork. </summary>
    public FanartTvIntegration FanartTv { get; set; } = new();

    /// <summary> TheAudioDB key for the media server's music artwork. </summary>
    public TheAudioDbIntegration TheAudioDb { get; set; } = new();

    /// <summary> Outbound, privacy-filtered task connection to Luna. </summary>
    public LunaIntegration Luna { get; set; } = new();
}

/// <summary> Connection settings for a Plex or Jellyfin media server. </summary>
public sealed class MediaServerIntegration
{
    /// <summary> Base URL of the media server (e.g. "http://192.168.1.10:32400"). </summary>
    public string BaseUrl { get; set; } = "";

    /// <summary> Authentication token (Plex) or API key (Jellyfin). Stored in plaintext — protected by the auth feature. </summary>
    public string Token { get; set; } = "";

    /// <summary> When <see langword="true"/>, triggers a library rescan on this server after each successful encode. </summary>
    public bool RescanOnComplete { get; set; } = false;

    /// <summary> Whether this integration is active. </summary>
    public bool Enabled { get; set; } = false;
}

/// <summary> Connection settings for a Sonarr, Radarr, or Lidarr instance. </summary>
public sealed class ArrIntegration
{
    /// <summary> Base URL of the Arr instance (e.g. "http://localhost:8989"). </summary>
    public string BaseUrl { get; set; } = "";

    /// <summary> API key for authenticating with the Arr instance. </summary>
    public string ApiKey { get; set; } = "";

    /// <summary> Whether this integration is active. </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    ///     Sonarr and Radarr only (Lidarr ignores it): once the rescan that follows a replaced original has finished, ask
    ///     the app to rename the files Snacks replaced with its own naming format, so a codec or quality in the name
    ///     matches the new file. Off by default. Nothing is renamed while the app's own renaming (Rename Episodes,
    ///     Rename Movies) is off.
    /// </summary>
    public bool RenameAfterRescan { get; set; } = false;
}

/// <summary> TheTVDB v4 connection settings. </summary>
public sealed class TvdbIntegration
{
    /// <summary> Project API key issued by TVDB. </summary>
    public string ApiKey { get; set; } = "";

    /// <summary> Optional subscriber PIN attached during <c>/v4/login</c>. </summary>
    public string? Pin { get; set; }

    /// <summary> Whether this integration is active. </summary>
    public bool Enabled { get; set; } = false;
}

/// <summary> TMDb connection settings. </summary>
public sealed class TmdbIntegration
{
    /// <summary> TMDb v3 read-access API key (preferred) or v4 bearer token. </summary>
    public string ApiKey { get; set; } = "";

    /// <summary> Whether this integration is active. </summary>
    public bool Enabled { get; set; } = false;
}

/// <summary>
///     fanart.tv settings for the media server's music artwork. Snacks sends its own built-in project key; the user's
///     optional personal key goes alongside it (fanart.tv then shows newly added artwork sooner). Never sent to cluster
///     workers (the media server runs on the master).
/// </summary>
public sealed class FanartTvIntegration
{
    /// <summary> The user's fanart.tv personal API key; empty = only Snacks' built-in project key is sent. </summary>
    public string PersonalKey { get; set; } = "";
}

/// <summary>
///     TheAudioDB settings for the media server's music artwork. Snacks uses TheAudioDB's free public key; a key the user
///     enters (a supporter's key) replaces it. Never sent to cluster workers (the media server runs on the master).
/// </summary>
public sealed class TheAudioDbIntegration
{
    /// <summary> The user's TheAudioDB API key; empty = Snacks' built-in free key. </summary>
    public string ApiKey { get; set; } = "";
}

/// <summary>
///     Non-secret Luna connector preferences. The scoped refresh credential is
///     persisted separately and is never returned by the integrations config API.
/// </summary>
public sealed class LunaIntegration
{
    /// <summary> Whether the outbound task worker should connect and poll. </summary>
    public bool Enabled { get; set; } = false;

    /// <summary> Official VeryLuna service root. </summary>
    public string BaseUrl { get; set; } = "https://veryluna.com";

    /// <summary> Share path-free, paginated title metadata from enabled Arr libraries. </summary>
    public bool AllowLibraryReads { get; set; } = false;

    /// <summary> Allow explicitly requested, idempotent Sonarr/Radarr add operations. </summary>
    public bool AllowLibraryChanges { get; set; } = false;
}
