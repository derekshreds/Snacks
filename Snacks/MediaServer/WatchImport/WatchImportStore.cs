using Snacks.Services;

namespace Snacks.MediaServer.WatchImport;

/// <summary> <c>config/watch-import.json</c>: per source, its server's account mappings, the schedule and the last run. No secrets. </summary>
public sealed class WatchImportConfig
{
    /// <summary> Per source (<c>plex</c>, <c>jellyfin</c>). </summary>
    public Dictionary<string, WatchSourceConfig> Sources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary> One source's import settings. </summary>
public sealed class WatchSourceConfig
{
    /// <summary> The server the mappings belong to (another server: they no longer apply). </summary>
    public string? ServerId { get; set; }

    /// <summary> Re-import the mapped accounts on a schedule. Opt-in: off by default. </summary>
    public bool ScheduleEnabled { get; set; }

    /// <summary> Hours between scheduled syncs (<see cref="WatchImportStore.IntervalChoices"/>). </summary>
    public int IntervalHours { get; set; } = WatchImportStore.DefaultIntervalHours;

    /// <summary> Source account → Snacks profile. </summary>
    public List<WatchUserMapping> Mappings { get; set; } = [];

    /// <summary> The last import or sync. </summary>
    public WatchRunSummary? LastRun { get; set; }
}

/// <summary> A source account mapped to a Snacks profile. </summary>
public sealed class WatchUserMapping
{
    /// <summary> The source's id for the account. </summary>
    public string SourceUserId { get; set; } = "";

    /// <summary> Its name when mapped (display only). </summary>
    public string SourceUserName { get; set; } = "";

    /// <summary> The Snacks profile. </summary>
    public int PlayerUserId { get; set; }
}

/// <summary> What the last run of a source did (counts only). </summary>
public sealed class WatchRunSummary
{
    /// <summary> UTC end. </summary>
    public DateTime At { get; set; }

    /// <summary> <c>import</c> (the page) or <c>sync</c> (the schedule). </summary>
    public string Kind { get; set; } = "";

    /// <summary> Whether every account was read and written. </summary>
    public bool Succeeded { get; set; }

    /// <summary> Why not (no secret, no path). </summary>
    public string? Error { get; set; }

    /// <summary> Accounts imported. </summary>
    public int Users { get; set; }

    /// <summary> Titles marked watched. </summary>
    public int NewlyWatched { get; set; }

    /// <summary> Resume positions brought over. </summary>
    public int ResumeImported { get; set; }

    /// <summary> Source titles that matched nothing. </summary>
    public int Unmatched { get; set; }
}

/// <summary> Loads and saves <see cref="WatchImportConfig"/> (<c>watch-import.json</c> in the config folder). Thread-safe. </summary>
public sealed class WatchImportStore
{
    /// <summary> The file. </summary>
    public const string FileName = "watch-import.json";

    /// <summary> The schedule's default interval. </summary>
    public const int DefaultIntervalHours = 6;

    /// <summary> Intervals the page offers (hours). </summary>
    public static readonly IReadOnlyList<int> IntervalChoices = [1, 3, 6, 12, 24];

    private readonly ConfigFileService _files;
    private readonly object _gate = new();
    private WatchImportConfig? _config;

    /// <summary> Creates the store (DI). </summary>
    /// <param name="files"> The config folder. </param>
    public WatchImportStore(ConfigFileService files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
    }

    /// <summary> A copy of one source's settings (defaults when none were saved). </summary>
    /// <param name="kind"> The source. </param>
    public WatchSourceConfig Get(WatchSourceKind kind)
    {
        lock (_gate)
        {
            var config = Load();
            return Copy(config.Sources.GetValueOrDefault(WatchSources.Wire(kind)) ?? new WatchSourceConfig());
        }
    }

    /// <summary> Changes one source's settings and saves the file. </summary>
    /// <param name="kind"> The source. </param>
    /// <param name="change"> The change (on a copy that is then stored). </param>
    public WatchSourceConfig Update(WatchSourceKind kind, Action<WatchSourceConfig> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            var config = Load();
            var source = Copy(config.Sources.GetValueOrDefault(WatchSources.Wire(kind)) ?? new WatchSourceConfig());
            change(source);
            source.IntervalHours = IntervalChoices.Contains(source.IntervalHours) ? source.IntervalHours : DefaultIntervalHours;
            config.Sources[WatchSources.Wire(kind)] = source;
            _files.Save(FileName, config);
            return Copy(source);
        }
    }

    private WatchImportConfig Load()
    {
        if (_config != null) return _config;
        var loaded = _files.Load<WatchImportConfig>(FileName);
        loaded.Sources = new Dictionary<string, WatchSourceConfig>(loaded.Sources ?? new(), StringComparer.OrdinalIgnoreCase);
        return _config = loaded;
    }

    private static WatchSourceConfig Copy(WatchSourceConfig source) => new()
    {
        ServerId = source.ServerId, ScheduleEnabled = source.ScheduleEnabled, IntervalHours = source.IntervalHours,
        Mappings = (source.Mappings ?? []).Select(m => new WatchUserMapping { SourceUserId = m.SourceUserId, SourceUserName = m.SourceUserName, PlayerUserId = m.PlayerUserId }).ToList(),
        LastRun = source.LastRun is { } run
            ? new WatchRunSummary { At = run.At, Kind = run.Kind, Succeeded = run.Succeeded, Error = run.Error, Users = run.Users, NewlyWatched = run.NewlyWatched, ResumeImported = run.ResumeImported, Unmatched = run.Unmatched }
            : null,
    };
}
