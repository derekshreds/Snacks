using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Snacks.MediaServer;

/// <summary>
///     Settings of the optional media server, persisted in <c>config/mediaserver.json</c> through
///     <see cref="Services.ConfigFileService"/> and overridable per property with
///     <c>SNACKS_MEDIA_&lt;Property&gt;</c> environment variables (e.g. <c>SNACKS_MEDIA_Enabled=true</c>).
///     The file is only written when an administrator saves the Media Server settings, so a
///     transcoder-only install never gets one.
/// </summary>
public sealed partial class MediaServerSettings
{
    /******************************************************************
     *  Feature
     ******************************************************************/

    /// <summary>
    ///     Whether the media server runs. Off by default: no mediaserver.db, no media workers,
    ///     and every <c>/api/media/v1</c> route answers <c>404 server_disabled</c>. Ignored
    ///     (always off) on cluster worker nodes.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary> Name players show for this server; empty = "Snacks". </summary>
    public string ServerName { get; set; } = "";

    /// <summary>
    ///     Whether players may connect from outside the local network. Takes effect only while
    ///     control-panel sign-in is enabled; remote access is meant to go through the owner's
    ///     own TLS reverse proxy.
    /// </summary>
    public bool AllowRemotePlayers { get; set; }

    /******************************************************************
     *  Limits
     ******************************************************************/

    /// <summary> Concurrent video playback sessions per player account (beyond → <c>stream_limit</c>). </summary>
    public int MaxSessionsPerAccount { get; set; } = 3;

    /// <summary>
    ///     Share (percent) of the measured encode throughput playback transcodes may claim before
    ///     new sessions are offered a lower quality or refused with <c>capacity</c>.
    /// </summary>
    public int TranscodeThroughputPercent { get; set; } = 70;

    /// <summary> Size limit of the shared transcode segment cache, in GB. </summary>
    public int TranscodeCacheMaxGb { get; set; } = 20;

    /// <summary>
    ///     Playback transcode chunks (video encodes) this server runs at the same time; more wait in a queue ordered by
    ///     when their segments are needed. One encode per CPU/hardware engine starts fastest.
    /// </summary>
    public int PlaybackLocalMaxConcurrency { get; set; } = 2;

    /// <summary>
    ///     This server encodes playback chunks itself too (default on). Off sends every playback transcode to the Snacks
    ///     cluster nodes that accept playback chunks (keeping this machine's encoders for batch work); with no such node ready,
    ///     new transcoded sessions are refused with <c>capacity</c>. Direct Play, Direct Stream copies and audio stay here.
    /// </summary>
    public bool PlaybackLocalEncodingEnabled { get; set; } = true;

    /// <summary>
    ///     Playback copy runs (video remux and audio renditions) this server lets <b>produce</b> at the same time, counted separately
    ///     from <see cref="PlaybackLocalMaxConcurrency"/>. A run writes ahead to its player's buffer (a remux at hundreds of times
    ///     realtime, an AAC conversion at about 25–105× realtime per core), then waits for the player, and a waiting run no longer
    ///     counts here (holding its slot for the whole session would make the ninth HLS viewer wait minutes). Runs kept
    ///     alive at once are bounded by <see cref="PlaybackLocalMaxResidentRuns"/>. Every HLS session keeps one such run on this
    ///     server (two for Direct Stream on Windows); cluster nodes take only video transcode chunks.
    /// </summary>
    public int PlaybackLocalMaxCopyRuns { get; set; } = 8;

    /// <summary>
    ///     Playback copy and audio processes this server keeps alive at once, waiting ones included — one per HLS
    ///     session (a Direct Stream copy and its audio share one process on Linux and macOS; two on Windows), each about 10 MB. At
    ///     the limit a run that has to start stops the run that has waited longest (it starts again where its player needs it),
    ///     and new HLS sessions whose runs would not fit are refused with <c>503 capacity</c> (<c>reason: "busy"</c>).
    /// </summary>
    public int PlaybackLocalMaxResidentRuns { get; set; } = 256;

    /// <summary>
    ///     Also encode ahead the quality just below the one a player is watching, at the lowest priority and only while
    ///     playback encoders are otherwise idle, so an adaptive down-switch finds segments ready. Off by default (it costs
    ///     encoder time most sessions never use).
    /// </summary>
    public bool PlaybackEncodeAheadLowerRung { get; set; }

    /// <summary>
    ///     Upload bandwidth playback may use in total, in Mb/s (0 = unlimited). New sessions whose qualities would exceed it
    ///     are offered lower ones, or refused with <c>capacity</c>; running sessions keep theirs.
    /// </summary>
    public int PlaybackEgressLimitMbps { get; set; }

    /// <summary>
    ///     Longest the transcoder defers replacing or deleting a file a player is reading, in seconds (0 = never wait).
    ///     After it, the file is replaced anyway and the player's session ends with <c>source_changed</c>.
    /// </summary>
    public int PlaybackLeaseWaitSeconds { get; set; } = 120;

    /// <summary> Size limit of resized artwork variants, in MB (originals are kept while referenced). </summary>
    public int ArtworkCacheMaxMb { get; set; } = 2048;

    /******************************************************************
     *  Background extras
     ******************************************************************/

    /// <summary>
    ///     Size limit of trickplay thumbnails (seek previews), in GB. The least recently used titles' thumbnails are removed
    ///     beyond it (never those of a title someone is playing); they are made again the next time the title plays.
    /// </summary>
    public int TrickplayCacheMaxGb { get; set; } = 20;

    /// <summary>
    ///     Muted motion previews on Home: short clips of a title, made in the background (never while you wait) for the titles Home
    ///     shows, at the lowest process priority. Off: none are made and Home shows the still picture.
    /// </summary>
    public bool PreviewsEnabled { get; set; } = true;

    /// <summary>
    ///     Also make previews for the rest of the library while the server is idle (newest first, until the preview size limit is
    ///     80 % used). Off: only the titles Home shows and recent additions get one.
    /// </summary>
    public bool PreviewsBackfill { get; set; } = true;

    /// <summary>
    ///     Size limit of motion previews, in GB (each is at most about 11 MB). The least recently shown are removed beyond it; they
    ///     are made again when Home shows the title.
    /// </summary>
    public int PreviewCacheMaxGb { get; set; } = 10;

    /// <summary>
    ///     Background extras (trickplay thumbnails, motion previews, resume frames) made at the same time. They run at the
    ///     lowest process priority on the CPU, below batch encodes and playback.
    /// </summary>
    public int MediaJobConcurrency { get; set; } = 1;

    /// <summary>
    ///     Pauses background extras: queued work waits (thumbnails for a title someone starts playing are still made, so the
    ///     player's seek previews work).
    /// </summary>
    public bool MediaJobsPaused { get; set; }

    /******************************************************************
     *  Storage
     ******************************************************************/

    /// <summary>
    ///     Persistent media-server data (artwork, keyframe indexes, subtitle cache, trickplay,
    ///     previews). Empty = <c>&lt;work&gt;/config/media-metadata</c>, which lives on the mapped
    ///     config volume in Docker/Unraid. Relative paths resolve against the work directory.
    /// </summary>
    public string MetadataPath { get; set; } = "";

    /// <summary>
    ///     Disposable transcode segment cache. Empty = <c>&lt;work&gt;/transcode-cache</c>; point it
    ///     at a fast disk or tmpfs mount. Relative paths resolve against the work directory.
    /// </summary>
    public string TranscodeCachePath { get; set; } = "";

    /******************************************************************
     *  Library Defaults
     ******************************************************************/

    /// <summary> Scan interval new libraries start with, in minutes; <c>0</c> = manual only. </summary>
    public int DefaultScanIntervalMinutes { get; set; } = 360;

    /// <summary> Days a missing file (and its catalog links) is kept before purge. </summary>
    public int MissingFileGraceDays { get; set; } = 30;

    /// <summary>
    ///     Safety guard: a scan that would mark more than this percentage of a library's available
    ///     files missing changes nothing and raises a warning instead (unmounted share protection).
    /// </summary>
    public int MissingFileGuardPercent { get; set; } = 20;

    /// <summary> Files probed in parallel during library scans. </summary>
    public int ProbeParallelism { get; set; } = 2;

    /******************************************************************
     *  Metadata
     ******************************************************************/

    /// <summary>
    ///     Language of titles, overviews and title logos fetched from TMDB, as an ISO 639-1 code with an
    ///     optional ISO 3166-1 region (<c>en-US</c>, <c>de-DE</c>, <c>fr</c>). Missing translations fall back
    ///     to English.
    /// </summary>
    public string MetadataLanguage { get; set; } = DefaultMetadataLanguage;

    /// <summary>
    ///     Whether titles are matched with TMDB and their titles, descriptions, cast and artwork fetched from it
    ///     (with the key under Settings → Connections → TMDb, or Snacks' built-in key). On by default, also for a
    ///     <c>mediaserver.json</c> written before the setting existed. Off keeps everything local: nothing is sent to
    ///     TMDB, titles use their folder and file names, and what was already fetched stays. Turning it back on
    ///     queues unmatched titles at once.
    /// </summary>
    public bool FetchTmdbMetadata { get; set; } = true;

    /// <summary>
    ///     Whether music is matched with MusicBrainz and artist photos, biographies, genres and missing album covers are
    ///     fetched online (MusicBrainz, Cover Art Archive, Wikipedia, Wikimedia Commons and fanart.tv, with Snacks'
    ///     built-in fanart.tv key plus the user's optional personal key under Settings → Connections). On by default, also for a <c>mediaserver.json</c> written before the setting
    ///     existed. Off keeps music local: nothing is sent, names and covers come from the files, artists show a mosaic
    ///     of their covers, and what was already fetched stays. Turning it back on queues music at once.
    /// </summary>
    public bool FetchMusicMetadata { get; set; } = true;

    /// <summary>
    ///     Country whose content ratings (certifications) feed parental controls: one of
    ///     <see cref="SupportedRatingCountries"/>. Titles without a certification for this country use the
    ///     US one.
    /// </summary>
    public string RatingCountry { get; set; } = DefaultRatingCountry;

    /// <summary>
    ///     Fewest titles a genre row on players' Home needs (1–20): thinner genres are skipped and the next of the profile's
    ///     larger genres takes their place, so Home never shows one-card genre rows.
    /// </summary>
    public int HomeMinGenreRowItems { get; set; } = DefaultHomeMinGenreRowItems;

    /// <summary>
    ///     On by default (a paused profile may go to the PIN screen): a PIN profile's
    ///     token is renewed during playback only while a live session of it on the device reported an advancing <c>playing</c> position
    ///     within <see cref="PinRenewalPlayingWindowMinutes"/> — a progress report with state <c>playing</c> more than 0.5 s past the position
    ///     the session last recorded (its previous report of any state, a PATCH's or DELETE's position, or its start). A paused or stalled
    ///     session renews nothing, so the profile locks when its current token runs out; the next such report lets renewals succeed again.
    /// </summary>
    public bool PinRenewalRequiresPlaying { get; set; } = true;

    /// <summary> The window of <see cref="PinRenewalRequiresPlaying"/>, minutes (1–120; default 10). </summary>
    public int PinRenewalPlayingWindowMinutes { get; set; } = 10;

    /// <summary>
    ///     Off by default: a renewal never lasts past the moment the playing title would end if watched
    ///     straight through from where its session started (that session's start plus the runtime that remained then) plus 30 minutes —
    ///     and still never past 24 h after the PIN was entered. A long pause or a stalled session therefore ends the chain sooner: the
    ///     PIN is asked again.
    /// </summary>
    public bool PinRenewalCapToRuntime { get; set; }

    /******************************************************************
     *  Player sign-in and PIN
     ******************************************************************/

    /// <summary>
    ///     How long a player's access token lasts, in minutes (3–10 080; default 720 = 12 h). A PIN profile locks again when it runs out
    ///     (unless it is renewed while playing). Applies to tokens issued after saving; a short one (minutes) is how a PIN lock is tried live.
    /// </summary>
    public int AccessTokenLifetimeMinutes { get; set; } = 720;

    /// <summary> How long a PIN profile's token renewed while playing lasts, in minutes (3–1 440; default 30). </summary>
    public int PinRenewedTokenLifetimeMinutes { get; set; } = 30;

    /// <summary> No renewal lasts past this long after the PIN was entered, in hours (1–168; default 24): then the PIN is asked whatever plays. </summary>
    public int PinRenewalHorizonHours { get; set; } = 24;

    /// <summary> Token requests (<c>POST /auth/token</c>) one device may make in a burst (1–1 000; default 10). </summary>
    public int TokenRequestBurst { get; set; } = 10;

    /// <summary> One more token request per device becomes available this often, in seconds (1–3 600; default 6: 10 a minute). </summary>
    public int TokenRequestRefillSeconds { get; set; } = 6;

    /// <summary> Wrong PINs allowed before the first lock (0–20; default 3). </summary>
    public int PinLockoutFreeFailures { get; set; } = 3;

    /// <summary> The first PIN lock, in seconds (1–3 600; default 5); each further wrong PIN doubles it. </summary>
    public int PinLockoutInitialSeconds { get; set; } = 5;

    /// <summary> The longest PIN lock, in minutes (1–1 440; default 15; at least the first lock). </summary>
    public int PinLockoutMaxMinutes { get; set; } = 15;

    /******************************************************************
     *  Playback tuning
     ******************************************************************/

    /// <summary>
    ///     A playback session's lease, in seconds (30–600; default 60): a session without a progress report for this long ends
    ///     (<c>expired</c>). Players report every 10 s.
    /// </summary>
    public int PlaybackLeaseSeconds { get; set; } = 60;

    /// <summary> A playback producer that writes nothing for this long is stopped and restarted (seconds, 10–600; default 30; longer for long segments). </summary>
    public int PlaybackStallTimeoutSeconds { get; set; } = 30;

    /// <summary>
    ///     How long a quality's far-start decode is kept after its player left it (seconds, 0–1 800; default 120; 0 = never): coming back to it
    ///     finds the decode done. It yields to any start a viewer waits for.
    /// </summary>
    public int PlaybackLeadGraceSeconds { get; set; } = 120;

    /// <summary>
    ///     How long past twice a segment's expected encode time (and its chunk's decode lead) this server waits for a cluster node's next
    ///     playback segment before it gives the chunk to another producer (seconds, 5–300; default 10).
    /// </summary>
    public int ClusterNodeSegmentTimeoutSeconds { get; set; } = 10;

    /// <summary>
    ///     Render Home's artwork sizes in the background as artwork arrives (default on), so a first Home finds them made. It waits while
    ///     playback starts or decodes a lead. Off: artwork sizes are made when first asked for.
    /// </summary>
    public bool ArtworkPrerenderEnabled { get; set; } = true;

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> Default of <see cref="HomeMinGenreRowItems"/>. </summary>
    public const int DefaultHomeMinGenreRowItems = 4;

    /// <summary> Default of <see cref="MetadataLanguage"/>. </summary>
    public const string DefaultMetadataLanguage = "en-US";

    /// <summary> Default of <see cref="RatingCountry"/>. </summary>
    public const string DefaultRatingCountry = "US";

    /// <summary> Countries whose certification ladders are known (ISO 3166-1 alpha-2). </summary>
    public static IReadOnlyList<string> SupportedRatingCountries { get; } = ["US", "GB", "CA", "AU", "NZ", "IE", "DE", "FR", "NL"];

    /// <summary>
    ///     <see cref="MetadataLanguage"/> in canonical casing (<c>de-DE</c>), or <see cref="DefaultMetadataLanguage"/>
    ///     when it is blank (= default) or malformed.
    /// </summary>
    [JsonIgnore]
    public string EffectiveMetadataLanguage
    {
        get
        {
            var value = (MetadataLanguage ?? "").Trim();
            if (!LanguageTag().IsMatch(value)) return DefaultMetadataLanguage;
            var dash = value.IndexOf('-');
            return dash < 0 ? value.ToLowerInvariant() : value[..dash].ToLowerInvariant() + "-" + value[(dash + 1)..].ToUpperInvariant();
        }
    }

    /// <summary> <see cref="RatingCountry"/> upper-cased, or <see cref="DefaultRatingCountry"/> when unsupported. </summary>
    [JsonIgnore]
    public string EffectiveRatingCountry
    {
        get
        {
            var value = (RatingCountry ?? "").Trim().ToUpperInvariant();
            return SupportedRatingCountries.Contains(value) ? value : DefaultRatingCountry;
        }
    }

    /// <summary> Display name players show: <see cref="ServerName"/>, or "Snacks" when blank. </summary>
    [JsonIgnore]
    public string EffectiveServerName => string.IsNullOrWhiteSpace(ServerName) ? "Snacks" : ServerName.Trim();

    /// <summary> Returns a deep copy (all members are value types or strings). </summary>
    public MediaServerSettings Clone() => (MediaServerSettings)MemberwiseClone();

    /// <summary> Returns human-readable validation errors; empty when the settings are valid. </summary>
    public IReadOnlyList<string> Validate() => Check();

    /// <summary>
    ///     The validation errors by setting (camelCase property → its message), so a form shows each beside
    ///     its field; empty when the settings are valid.
    /// </summary>
    public IReadOnlyDictionary<string, string> ValidateFields() => Check().Fields;

    /// <summary>
    ///     The validation errors one by one — the setting each names, its message, and the other settings a
    ///     cross-field rule reads — in the order <see cref="Validate"/> lists them; empty when the settings are valid.
    /// </summary>
    internal IReadOnlyList<SettingProblem> Issues() => Check().Details;

    private Problems Check()
    {
        var errors = new Problems();

        if ((ServerName ?? "").Trim().Length > 64)
            errors.Add(nameof(ServerName), "Server name must be 64 characters or fewer.");

        Range(errors, MaxSessionsPerAccount, 1, 50, "Max sessions per account");
        Range(errors, TranscodeThroughputPercent, 10, 100, "Transcode throughput share");
        Range(errors, TranscodeCacheMaxGb, 1, 100_000, "Transcode cache size (GB)");
        Range(errors, PlaybackLocalMaxConcurrency, 1, 16, "Simultaneous playback encodes");
        Range(errors, PlaybackLocalMaxCopyRuns, 1, 64, "Simultaneous playback copy runs");
        Range(errors, PlaybackLocalMaxResidentRuns, 1, 4096, "Live playback copy runs");
        Range(errors, PlaybackLeaseWaitSeconds, 0, 1800, "Wait for players before replacing a file (seconds)");
        Range(errors, PlaybackEgressLimitMbps, 0, 100_000, "Playback upload limit (Mb/s; 0 = unlimited)");
        Range(errors, ArtworkCacheMaxMb, 64, 1_048_576, "Artwork cache size (MB)");
        Range(errors, TrickplayCacheMaxGb, 1, 100_000, "Trickplay thumbnails size (GB)");
        Range(errors, PreviewCacheMaxGb, 1, 100_000, "Motion previews size (GB)");
        Range(errors, MediaJobConcurrency, 1, 4, "Background extras at once");
        if (DefaultScanIntervalMinutes != 0)
            Range(errors, DefaultScanIntervalMinutes, 5, 10_080, "Default scan interval (minutes; 0 = manual)");
        Range(errors, MissingFileGraceDays, 1, 365, "Missing-file grace period (days)");
        Range(errors, MissingFileGuardPercent, 1, 100, "Missing-file guard (%)");
        Range(errors, ProbeParallelism, 1, 16, "Probe parallelism");
        Range(errors, HomeMinGenreRowItems, 1, 20, "Fewest titles in a Home genre row");
        Range(errors, PinRenewalPlayingWindowMinutes, 1, 120, "PIN renewal playing window (minutes)");
        Range(errors, AccessTokenLifetimeMinutes, 3, 10_080, "Player sign-in lifetime (minutes)");
        Range(errors, PinRenewedTokenLifetimeMinutes, 3, 1440, "PIN renewal lifetime (minutes)");
        Range(errors, PinRenewalHorizonHours, 1, 168, "PIN renewal limit (hours)");
        Range(errors, TokenRequestBurst, 1, 1000, "Token requests per device in a burst");
        Range(errors, TokenRequestRefillSeconds, 1, 3600, "Token request refill (seconds)");
        Range(errors, PinLockoutFreeFailures, 0, 20, "Wrong PINs before a lock");
        Range(errors, PinLockoutInitialSeconds, 1, 3600, "First PIN lock (seconds)");
        Range(errors, PinLockoutMaxMinutes, 1, 1440, "Longest PIN lock (minutes)");
        if (PinLockoutMaxMinutes * 60 < PinLockoutInitialSeconds && !errors.Fields.ContainsKey(Camel(nameof(PinLockoutMaxMinutes))))
            errors.Add(nameof(PinLockoutMaxMinutes), "Longest PIN lock must be at least the first lock.", nameof(PinLockoutInitialSeconds));
        Range(errors, PlaybackLeaseSeconds, 30, 600, "Playback session lease (seconds)");
        Range(errors, PlaybackStallTimeoutSeconds, 10, 600, "Stalled producer timeout (seconds)");
        Range(errors, PlaybackLeadGraceSeconds, 0, 1800, "Keep a left quality's decode (seconds; 0 = never)");
        Range(errors, ClusterNodeSegmentTimeoutSeconds, 5, 300, "Cluster node segment wait (seconds)");

        // Blank means "the default" (the tab shows it as the placeholder); it is saved as the default.
        var language = (MetadataLanguage ?? "").Trim();
        if (language.Length > 0 && !LanguageTag().IsMatch(language))
            errors.Add(nameof(MetadataLanguage), "Metadata language must be a two-letter language code with an optional region, such as en-US or de-DE.");
        var country = (RatingCountry ?? "").Trim().ToUpperInvariant();
        if (country.Length > 0 && !SupportedRatingCountries.Contains(country))
            errors.Add(nameof(RatingCountry), $"Rating country must be one of {string.Join(", ", SupportedRatingCountries)}.");

        PathRule(errors, MetadataPath, "Metadata path");
        PathRule(errors, TranscodeCachePath, "Transcode cache path");
        return errors;
    }

    private static void Range(List<string> errors, int value, int min, int max, string label, [CallerArgumentExpression(nameof(value))] string field = "")
    {
        if (value < min || value > max)
            Add(errors, field, $"{label} must be between {min} and {max}.");
    }

    private static void PathRule(List<string> errors, string? value, string label, [CallerArgumentExpression(nameof(value))] string field = "")
    {
        if (string.IsNullOrEmpty(value)) return;
        if (value.Length > 1024)
            Add(errors, field, $"{label} must be 1024 characters or fewer.");
        else if (value.Any(char.IsControl) || value.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            Add(errors, field, $"{label} contains characters that are not allowed in a path.");
    }

    private static void Add(List<string> errors, string field, string message)
    {
        if (errors is Problems problems) problems.Add(field, message);
        else errors.Add(message);
    }

    internal static string Camel(string name) => JsonNamingPolicy.CamelCase.ConvertName(name);

    /// <summary>
    ///     The error list <see cref="Validate"/> answers, with each error's setting (camelCase) beside it, and each error's details
    ///     (<see cref="SettingProblem"/>): the property it names and those a cross-field rule
    ///     reads too.
    /// </summary>
    private sealed class Problems : List<string>
    {
        public Dictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);

        public List<SettingProblem> Details { get; } = [];

        public void Add(string field, string message, params string[] others)
        {
            Add(message);
            if (field.Length == 0) return;
            Fields.TryAdd(Camel(field), message);
            Details.Add(new SettingProblem(field, message, others));
        }
    }

    /// <summary> ISO 639-1 language with an optional ISO 3166-1 region, any casing. </summary>
    [GeneratedRegex(@"^[A-Za-z]{2}(-[A-Za-z]{2})?$", RegexOptions.CultureInvariant)]
    private static partial Regex LanguageTag();
}

/// <summary>
///     One validation error of <see cref="MediaServerSettings"/> — the property it names (the field a form
///     shows it beside, and the one <see cref="MediaServerSettingsStore"/> resets to its default first), its message, and the other properties
///     a cross-field rule reads (reset after it, when resetting the named one alone does not satisfy the rule).
/// </summary>
/// <param name="Property"> The property the error names (PascalCase, a <see cref="MediaServerSettings"/> member). </param>
/// <param name="Message"> The message. </param>
/// <param name="Others"> The other properties the rule reads (PascalCase); empty for a single-field rule. </param>
internal sealed record SettingProblem(string Property, string Message, IReadOnlyList<string> Others)
{
    /// <summary> <see cref="Property"/> in camelCase (the settings' JSON and <c>fieldErrors</c> key). </summary>
    public string Field => MediaServerSettings.Camel(Property);

    /// <summary> <see cref="Field"/>, then <see cref="Others"/> in camelCase. </summary>
    public IEnumerable<string> Involved => Others.Select(MediaServerSettings.Camel).Prepend(Field);
}
