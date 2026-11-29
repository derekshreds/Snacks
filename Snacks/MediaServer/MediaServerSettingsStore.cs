using Snacks.Services;

namespace Snacks.MediaServer;

/// <summary>
///     Loads and saves <see cref="MediaServerSettings"/> (<c>config/mediaserver.json</c>) and layers the
///     <c>SNACKS_MEDIA_*</c> environment overrides on top, following the same rules as the other
///     config files: env values are applied in memory on every load, never written to disk, and
///     env-locked properties keep their on-file value when the UI saves.
///     <para>An environment value outside its range runs as the default, as at load — reported by its variable
///     (<see cref="EnvWarnings"/>), never a reason to refuse a save of the other settings (validating the raw value on save would answer
///     every save <c>400</c> for one bad <c>SNACKS_MEDIA_*</c> value, enabling the media server included, on a field the panel locks).</para>
///     <para>Every rule — a field's own range and a rule between fields — judges
///     the values the server runs. An environment value is never a reason to refuse a save: out of its range it runs as its default; breaking a
///     rule against another value it yields (runs its default) before any value the administrator saved is touched; not readable as its
///     setting's type it is skipped (the file's value runs) — each named by its variable. A submitted value is refused, beside its own field
///     and naming every variable involved with its value, when it breaks a rule against an environment value as the server runs it now; it
///     is never silently replaced.</para>
/// </summary>
public sealed class MediaServerSettingsStore
{
    /// <summary> Config file name under the work directory's <c>config/</c> folder. </summary>
    public const string FileName = "mediaserver.json";

    private readonly ConfigFileService  _configFiles;
    private readonly object             _lock = new();
    private volatile Effective          _state;

    /// <summary> Creates the store and loads the current settings (the file is not created). </summary>
    /// <param name="configFiles"> Atomic config-file access. </param>
    public MediaServerSettingsStore(ConfigFileService configFiles)
    {
        ArgumentNullException.ThrowIfNull(configFiles);
        _configFiles = configFiles;
        _state       = LoadEffective();
    }

    /******************************************************************
     *  Public API
     ******************************************************************/

    /// <summary>
    ///     The effective settings (file + environment overrides). The instance is replaced on
    ///     every save and must be treated as read-only.
    /// </summary>
    public MediaServerSettings Current => _state.Settings;

    /// <summary>
    ///     The <c>SNACKS_MEDIA_*</c> values <see cref="Current"/> could not use — each out of its range, or
    ///     breaking a rule between settings that only environment values set — and the default it runs instead, by variable; empty when every
    ///     environment value is in use. The settings pane shows them.
    /// </summary>
    public IReadOnlyList<MediaServerEnvWarning> EnvWarnings => _state.EnvWarnings;

    /// <summary>
    ///     Raised after <see cref="Save"/> stored new settings (outside the store's lock) — and after
    ///     <see cref="ReloadForTests"/> read them again, so what follows the settings (<see cref="MediaServerTuning"/>'s option instances) never goes
    ///     stale. Handlers must be quick and must not throw — e.g. the catalog matcher only wakes up to apply a changed rating country or
    ///     metadata language.
    /// </summary>
    public event Action? Saved;

    /// <summary> camelCase paths of properties currently pinned by <c>SNACKS_MEDIA_*</c> variables. </summary>
    public IReadOnlyList<string> EnvLockedPaths =>
        EnvConfigOverrides.LockedPaths(EnvConfigOverrides.MediaServerPrefix, typeof(MediaServerSettings));

    /// <summary>
    ///     Validates and persists <paramref name="incoming"/>. Env-locked properties are restored
    ///     from the on-disk file before writing, so the file never absorbs an environment value.
    /// </summary>
    /// <param name="incoming"> The settings submitted by the administrator. </param>
    /// <returns> The new effective settings (environment overrides re-applied). </returns>
    /// <exception cref="ArgumentException">
    ///     When validation fails; the message lists every problem. Only problems a submitted value takes part in
    ///     (<see cref="CheckForSave"/>); one the environment alone causes runs as the default (<see cref="EnvWarnings"/>).
    /// </exception>
    public MediaServerSettings Save(MediaServerSettings incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);

        var toWrite = incoming.Clone();
        toWrite.ServerName         = (toWrite.ServerName ?? "").Trim();
        toWrite.MetadataPath       = (toWrite.MetadataPath ?? "").Trim();
        toWrite.TranscodeCachePath = (toWrite.TranscodeCachePath ?? "").Trim();
        toWrite.MetadataLanguage   = (toWrite.MetadataLanguage ?? "").Trim();
        toWrite.RatingCountry      = (toWrite.RatingCountry ?? "").Trim();

        MediaServerSettings saved;
        lock (_lock)
        {
            var fileState = _configFiles.Load<MediaServerSettings>(FileName);
            EnvConfigOverrides.RestoreLockedValues(toWrite, fileState, EnvConfigOverrides.MediaServerPrefix);

            var check = CheckForSave(toWrite, _state.Settings);
            if (check.Errors.Count > 0)
                throw new ArgumentException(string.Join(" ", check.Errors));

            // Valid values are stored in canonical casing (de-DE, GB).
            toWrite.MetadataLanguage = toWrite.EffectiveMetadataLanguage;
            toWrite.RatingCountry    = toWrite.EffectiveRatingCountry;

            _configFiles.Save(FileName, toWrite);
            _state = WithEnvironment(toWrite.Clone());
            saved  = _state.Settings;
        }
        RaiseSaved();
        return saved;
    }

    /// <summary>
    ///     A test seam: re-reads the file and environment. Raises <see cref="Saved"/> like a save, so bound options follow (changing
    ///     <see cref="Current"/> alone would leave them stale).
    ///     <para>No production path changes these settings outside
    ///     <see cref="Save"/> — <c>config/mediaserver.json</c> is written only by it (the settings API and the media jobs' pause), nothing
    ///     watches the file (a hand edit applies at the next start, as with every config file), and the <c>SNACKS_MEDIA_*</c> environment is
    ///     read once per process (<see cref="EnvConfigOverrides"/> keeps its snapshot). So only tests call this.</para>
    /// </summary>
    internal MediaServerSettings ReloadForTests()
    {
        MediaServerSettings current;
        lock (_lock)
        {
            _state  = LoadEffective();
            current = _state.Settings;
        }
        RaiseSaved();
        return current;
    }

    /// <summary>
    ///     What a save of <paramref name="incoming"/> must refuse, judged against
    ///     <see cref="Current"/> (see <see cref="CheckForSave(MediaServerSettings, MediaServerSettings)"/>).
    /// </summary>
    /// <param name="incoming"> The submitted settings (not modified). </param>
    internal SettingsSaveCheck CheckForSave(MediaServerSettings incoming) => CheckForSave(incoming, _state.Settings);

    /// <summary>
    ///     What a save of <paramref name="incoming"/> must refuse — every
    ///     validation error a submitted (not environment-set) value takes part in, judged on the values the server would run: the submitted
    ///     ones, and each environment-set one <b>as the server runs it now</b> (<paramref name="current"/>: an out-of-range value at its
    ///     default, one that yields to a rule at its default, one in effect as set). Each lands beside the submitted field it concerns; a rule
    ///     broken against environment values names each variable, its value and what the server runs, whichever field the environment sets.
    ///     An error only environment values cause refuses nothing (the server runs a default instead: <see cref="EnvWarnings"/>). And — never a
    ///     silent change — a save whose submitted value the server would then replace (<c>Sanitize</c>
    ///     resets only a value that breaks a rule an environment value cannot yield to) is refused beside that value.
    ///     <para>Judging the raw environment values (applied over the submission) would let one out of range still break a rule between
    ///     fields — <c>PinLockoutInitialSeconds=5000</c> would refuse every save, enabling the media server included — and a submitted value
    ///     the server then reset would pass silently.</para>
    /// </summary>
    /// <param name="incoming"> The submitted settings (not modified). </param>
    /// <param name="current"> The settings the server runs now (the environment applied and sanitized). </param>
    internal static SettingsSaveCheck CheckForSave(MediaServerSettings incoming, MediaServerSettings current)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(current);
        var variables = EnvVariables();
        var judged    = incoming.Clone();
        foreach (var field in variables.Keys)
            if (PropertyOf(field) is { } property) property.SetValue(judged, property.GetValue(current));
        var errors      = new List<string>();
        var fieldErrors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var problem in judged.Issues())
        {
            var submitted = problem.Involved.FirstOrDefault(field => !variables.ContainsKey(field));
            if (submitted == null) continue;
            var message = Naming(problem.Message, problem.Involved, variables, current);
            errors.Add(message);
            fieldErrors.TryAdd(submitted, message);
        }
        if (errors.Count > 0) return new SettingsSaveCheck(errors, fieldErrors);

        // Never a silent change: what the server would run after this save keeps every submitted value.
        var applied = EnvConfigOverrides.Apply(incoming.Clone(), EnvConfigOverrides.MediaServerPrefix);
        Sanitize(applied, EnvProperties(variables), out var reset, out var reasons);
        foreach (var name in reset)
        {
            var field = MediaServerSettings.Camel(name);
            if (variables.ContainsKey(field)) continue;
            var involved = applied.Issues().FirstOrDefault(p => p.Property == name || p.Others.Contains(name))?.Involved ?? new[] { field };
            var message = Naming(reasons[name], involved, variables, current);
            errors.Add(message);
            fieldErrors.TryAdd(field, message);
        }
        return new SettingsSaveCheck(errors, fieldErrors);
    }

    /// <summary>
    ///     <paramref name="message"/>, naming each environment variable among <paramref name="involved"/> — its
    ///     value and what the server runs — so a refusal never reads against a field that shows another value.
    /// </summary>
    private static string Naming(string message, IEnumerable<string> involved, Dictionary<string, (string Variable, string Value)> variables, MediaServerSettings current)
    {
        var named = involved.Where(variables.ContainsKey).Distinct()
                            .Select(field => $"{variables[field].Variable}={variables[field].Value} sets {field}; the server runs {PropertyOf(field)?.GetValue(current)}")
                            .ToList();
        return named.Count == 0 ? message : $"{message} ({string.Join("; ", named)}.)";
    }

    /// <summary>
    ///     The settings the server would run for <paramref name="incoming"/> — the environment applied, then any
    ///     value still out of range at its default (what <see cref="Save"/> leaves in <see cref="Current"/>). Nothing is logged.
    /// </summary>
    /// <param name="incoming"> The submitted settings (not modified). </param>
    internal static MediaServerSettings EffectiveOf(MediaServerSettings incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        return WithEnvironment(incoming.Clone(), log: false).Settings;
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private void RaiseSaved()
    {
        try
        {
            Saved?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Media server: a settings-change handler failed");
        }
    }

    private Effective LoadEffective()
        => WithEnvironment(_configFiles.Load<MediaServerSettings>(FileName));

    /// <summary> camelCase setting → the <c>SNACKS_MEDIA_*</c> variable that sets it and its raw value. </summary>
    private static Dictionary<string, (string Variable, string Value)> EnvVariables()
    {
        var variables = new Dictionary<string, (string Variable, string Value)>(StringComparer.Ordinal);
        foreach (var (path, variable, value) in EnvConfigOverrides.LockedVariables(EnvConfigOverrides.MediaServerPrefix, typeof(MediaServerSettings)))
            variables.TryAdd(path, (variable, value));
        return variables;
    }

    /// <summary> The settings' properties by camelCase name (the settings are flat). </summary>
    private static readonly Dictionary<string, System.Reflection.PropertyInfo> Properties =
        typeof(MediaServerSettings).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                                   .Where(property => property.CanRead && property.CanWrite)
                                   .ToDictionary(property => MediaServerSettings.Camel(property.Name), StringComparer.Ordinal);

    private static System.Reflection.PropertyInfo? PropertyOf(string camel) => Properties.GetValueOrDefault(camel);

    /// <summary> The PascalCase properties <paramref name="variables"/> set. </summary>
    private static HashSet<string> EnvProperties(Dictionary<string, (string Variable, string Value)> variables)
        => variables.Keys.Select(PropertyOf).Where(property => property != null).Select(property => property!.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    ///     Applies the <c>SNACKS_MEDIA_*</c> overrides. A hand-edited or env-supplied value outside
    ///     the supported range must not stop the transcoder from starting, so offending values
    ///     fall back to their defaults (with a warning). Each environment value so replaced is named by its
    ///     variable, in the log and in <see cref="EnvWarnings"/>. Environment values yield first (<c>Sanitize</c>),
    ///     and a variable whose value cannot be read as its setting's type — skipped, the file's value runs — is listed too.
    /// </summary>
    private static Effective WithEnvironment(MediaServerSettings settings, bool log = true)
    {
        EnvConfigOverrides.Apply(settings, EnvConfigOverrides.MediaServerPrefix);
        var variables = EnvVariables();
        var unread    = EnvConfigOverrides.RejectedVariables(EnvConfigOverrides.MediaServerPrefix, typeof(MediaServerSettings));

        var problems = settings.Issues();
        if (problems.Count == 0 && unread.Count == 0) return new Effective(Canonical(settings), []);

        var fixedUp   = Sanitize(settings, EnvProperties(variables), out var reset, out var reasons);
        var defaults  = new MediaServerSettings();
        var warnings  = new List<MediaServerEnvWarning>();
        foreach (var property in reset)
        {
            var field   = MediaServerSettings.Camel(property);
            var message = reasons[property];
            var value   = typeof(MediaServerSettings).GetProperty(property)!.GetValue(defaults);
            if (variables.TryGetValue(field, out var env))
            {
                warnings.Add(new MediaServerEnvWarning(env.Variable, field, env.Value, message, value));
                if (log) Log.Warning("Media server: {Variable}={Value} cannot be used ({Message}); using the default {Default}", env.Variable, env.Value, message, value);
            }
            else if (log)
                Log.Warning("Media server: {Property} in {File} cannot be used ({Message}); using the default {Default}", property, FileName, message, value);
        }
        // A value that is no value of its setting's type was skipped (as the docs promise: the file's value runs, the field is not
        // locked); it is named like the others, with the value in effect. EnvConfigOverrides logged it once. The pane shows this note
        // under the field, so it must not say "the setting below".
        foreach (var (field, variable, raw, expected) in unread)
            if (PropertyOf(field) is { } property)
                warnings.Add(new MediaServerEnvWarning(variable, field, raw, $"Not a value of this setting: it {expected}. The saved value of this setting applies.", property.GetValue(fixedUp)));
        return new Effective(Canonical(fixedUp), warnings);
    }

    /// <summary> Puts the metadata language and rating country in canonical casing (<c>de-DE</c>, <c>GB</c>). </summary>
    private static MediaServerSettings Canonical(MediaServerSettings settings)
    {
        settings.MetadataLanguage = settings.EffectiveMetadataLanguage;
        settings.RatingCountry    = settings.EffectiveRatingCountry;
        return settings;
    }

    /// <summary>
    ///     A copy of <paramref name="settings"/> with every invalid value at its default. Each error resets the
    ///     setting it names (the one its message is about and a form shows it beside); a cross-field rule that the named setting's default
    ///     still breaks then resets the other settings it reads. Resetting the first property, in declaration order, whose reset lowers the
    ///     error count would be wrong: "Longest PIN lock must be at least the first lock" would reset the first lock (declared first), not
    ///     the longest lock it names.
    ///     Every default satisfies every rule, so three passes always end valid.
    /// </summary>
    /// <param name="settings"> The settings (not modified). </param>
    /// <param name="reset"> The properties (PascalCase) set to their default, in the order they were reset. </param>
    internal static MediaServerSettings Sanitize(MediaServerSettings settings, out IReadOnlyList<string> reset)
        => Sanitize(settings, new HashSet<string>(StringComparer.Ordinal), out reset, out _);

    /// <summary>
    ///     <see cref="Sanitize(MediaServerSettings, out IReadOnlyList{string})"/> where <paramref name="fromEnvironment"/> (PascalCase) are set
    ///     by <c>SNACKS_MEDIA_*</c> variables. An environment value out of its own range is
    ///     reset first, so no rule between fields ever judges it; then a rule that environment values take part in resets them first (the
    ///     named one, then the others) — a value the administrator saved is reset only when that is not enough; and an environment value so
    ///     reset that no longer breaks anything once the rest is valid is put back. Rules between saved values alone reset the named
    ///     setting first, as above.
    /// </summary>
    /// <param name="settings"> The settings (not modified). </param>
    /// <param name="fromEnvironment"> The properties environment variables set (PascalCase). </param>
    /// <param name="reset"> The properties (PascalCase) set to their default, in the order they were reset. </param>
    /// <param name="reasons"> Why each was reset (the message of the error that reset it). </param>
    internal static MediaServerSettings Sanitize(MediaServerSettings settings, IReadOnlySet<string> fromEnvironment, out IReadOnlyList<string> reset,
                                                 out IReadOnlyDictionary<string, string> reasons)
    {
        var defaults = new MediaServerSettings();
        var fixedUp  = settings.Clone();
        var changed  = new List<string>();
        var why      = new Dictionary<string, string>(StringComparer.Ordinal);
        var yielded  = new List<string>();

        // 1. An environment value outside its own range runs as its default before any rule between fields reads it.
        foreach (var problem in fixedUp.Issues())
            if (problem.Others.Count == 0 && fromEnvironment.Contains(problem.Property) && Differs(problem.Property)) Reset(problem.Property, problem.Message);

        // 2. The rest, environment values first.
        for (var pass = 0; pass < 3; pass++)
        {
            var problems = fixedUp.Issues();
            if (problems.Count == 0) break;
            foreach (var problem in problems)
            {
                if (!fixedUp.Issues().Any(p => p.Property == problem.Property && p.Message == problem.Message)) continue;   // an earlier reset fixed it
                string[] fromEnv = fromEnvironment.Contains(problem.Property) && Differs(problem.Property)
                    ? [problem.Property]
                    : [.. problem.Others.Where(other => fromEnvironment.Contains(other) && Differs(other))];
                if (fromEnv.Length > 0)
                {
                    foreach (var target in fromEnv)
                    {
                        Reset(target, problem.Message);
                        if (problem.Others.Count > 0) yielded.Add(target);
                    }
                    continue;
                }
                string[] targets = Differs(problem.Property) ? [problem.Property] : [.. problem.Others.Where(Differs)];
                foreach (var target in targets) Reset(target, problem.Message);
            }
        }

        // 3. An environment value that yielded to a rule but fits now (a saved value was reset after all) is put back.
        foreach (var target in yielded.Distinct())
        {
            var property = typeof(MediaServerSettings).GetProperty(target)!;
            var before   = property.GetValue(fixedUp);
            property.SetValue(fixedUp, property.GetValue(settings));
            if (fixedUp.Issues().Count == 0)
            {
                changed.Remove(target);
                why.Remove(target);
            }
            else property.SetValue(fixedUp, before);
        }
        reset   = changed;
        reasons = why;
        return fixedUp;

        bool Differs(string name)
        {
            var property = typeof(MediaServerSettings).GetProperty(name)!;
            return !Equals(property.GetValue(fixedUp), property.GetValue(defaults));
        }

        void Reset(string target, string message)
        {
            var property = typeof(MediaServerSettings).GetProperty(target)!;
            property.SetValue(fixedUp, property.GetValue(defaults));
            if (!changed.Contains(target)) changed.Add(target);
            why.TryAdd(target, message);
        }
    }

    /// <summary> The effective settings and the environment values they could not use. </summary>
    private sealed record Effective(MediaServerSettings Settings, IReadOnlyList<MediaServerEnvWarning> EnvWarnings);
}

/// <summary>
///     A <c>SNACKS_MEDIA_*</c> value the server does not use — out of its range, or breaking a rule between
///     settings — and what it runs instead. Listed in <c>GET</c>/<c>PUT /api/media-server/settings</c> as <c>envWarnings</c>.
/// </summary>
/// <param name="Variable"> The variable, as the environment spells it (e.g. <c>SNACKS_MEDIA_AccessTokenLifetimeMinutes</c>). </param>
/// <param name="Field"> The setting it sets (camelCase). </param>
/// <param name="Value"> Its raw value. </param>
/// <param name="Message"> Why it cannot be used (the validation message). </param>
/// <param name="Using"> The value the server runs instead (the setting's default). </param>
public sealed record MediaServerEnvWarning(string Variable, string Field, string Value, string Message, object? Using);

/// <summary> What a save must refuse (<see cref="MediaServerSettingsStore.CheckForSave"/>). </summary>
/// <param name="Errors"> The messages, in validation order (empty: the save may go on). </param>
/// <param name="FieldErrors"> camelCase setting → message, beside the submitted field each concerns. </param>
internal sealed record SettingsSaveCheck(IReadOnlyList<string> Errors, IReadOnlyDictionary<string, string> FieldErrors);
