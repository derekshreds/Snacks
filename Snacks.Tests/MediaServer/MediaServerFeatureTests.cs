using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Snacks.MediaServer;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.State;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Realtime;
using Snacks.Services;
using Snacks.Tests.MediaServer.Browse;
using Snacks.Tests.MediaServer.Playback;
using Xunit;
using static Snacks.Tests.MediaServer.MediaSettingsTable;
using static Snacks.Tests.MediaServer.Accounts.MediaSettingsApi;

namespace Snacks.Tests.MediaServer;

/// <summary>
///     The media server's on/off switch: off by default with no database or storage created,
///     runtime enable (storage prepared, mediaserver.db migrated) and disable, worker-node override,
///     SNACKS_MEDIA_* overrides, failure handling and single-flighted transitions. And its settings: the tuning options (token
///     lifetimes, PIN renewal horizon, token budget, PIN lockout, the lease, the stall timeout and lead grace, the cluster node segment
///     wait, the artwork pre-render switch) live in mediaserver.json with their former defaults, every range is checked on both edges,
///     a save or a reload reaches the bound options at once, an invalid file is reset at the setting its error names, every rule judges
///     the values the server runs, and the control panel offers each setting with the server's range and help text.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class MediaServerFeatureTests : IDisposable
{
    private readonly MediaServerTestContext _ctx = new();

    public void Dispose()
    {
        EnvConfigOverrides.SetEnvironmentForTesting(null);
        _ctx.Dispose();
    }

    /******************************************************************
     *  Off by default
     ******************************************************************/

    [Fact]
    public async Task Off_by_default_creates_no_database_storage_or_config_file()
    {
        await _ctx.Feature.InitializeAsync();

        _ctx.Feature.State.Should().Be(MediaServerState.Off);
        _ctx.Feature.IsEnabled.Should().BeFalse();
        _ctx.Feature.EnabledToken.IsCancellationRequested.Should().BeTrue();
        _ctx.AnyDatabaseFileExists().Should().BeFalse();
        Directory.Exists(_ctx.DefaultMetadataPath).Should().BeFalse();
        Directory.Exists(_ctx.DefaultTranscodeCachePath).Should().BeFalse();
        File.Exists(Path.Combine(_ctx.ConfigDir, MediaServerSettingsStore.FileName)).Should().BeFalse();
    }

    [Fact]
    public void Defaults_are_safe()
    {
        var settings = new MediaServerSettings();

        settings.Enabled.Should().BeFalse();
        settings.AllowRemotePlayers.Should().BeFalse();
        settings.MetadataPath.Should().BeEmpty();
        settings.TranscodeCachePath.Should().BeEmpty();
        settings.Validate().Should().BeEmpty();
        settings.EffectiveServerName.Should().Be("Snacks");
    }

    /******************************************************************
     *  Runtime enable / disable
     ******************************************************************/

    [Fact]
    public async Task Runtime_enable_migrates_the_database_and_creates_both_storage_paths()
    {
        await _ctx.Feature.InitializeAsync();
        var changes = new List<MediaServerState>();
        _ctx.Feature.StateChanged += (_, e) => changes.Add(e.Current);

        await _ctx.SetEnabledAsync(true);

        _ctx.Feature.State.Should().Be(MediaServerState.On);
        _ctx.Feature.IsEnabled.Should().BeTrue();
        _ctx.Feature.EnabledToken.IsCancellationRequested.Should().BeFalse();
        changes.Should().Equal(MediaServerState.Starting, MediaServerState.On);

        File.Exists(_ctx.DatabasePath).Should().BeTrue();
        Directory.Exists(_ctx.DefaultMetadataPath).Should().BeTrue();
        Directory.Exists(_ctx.DefaultTranscodeCachePath).Should().BeTrue();

        await using var connection = new SqliteConnection($"Data Source={_ctx.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        Scalar(connection, "PRAGMA journal_mode;").Should().Be("wal");
        Scalar(connection, "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId LIMIT 1;").Should().EndWith("_InitialCreate");
        Scalar(connection, "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC LIMIT 1;").Should().EndWith("_AddMusicMetadataColumns");
        Scalar(connection, "SELECT count(*) FROM sqlite_master WHERE name = 'CatalogItemSearch';").Should().Be("1");
    }

    [Fact]
    public async Task Disable_turns_routes_off_and_cancels_the_enabled_token()
    {
        await _ctx.SetEnabledAsync(true);
        var token = _ctx.Feature.EnabledToken;

        await _ctx.SetEnabledAsync(false);

        _ctx.Feature.State.Should().Be(MediaServerState.Off);
        _ctx.Feature.IsEnabled.Should().BeFalse();
        token.IsCancellationRequested.Should().BeTrue();

        // Re-enabling starts a fresh enabled period.
        await _ctx.SetEnabledAsync(true);
        _ctx.Feature.IsEnabled.Should().BeTrue();
        _ctx.Feature.EnabledToken.Should().NotBe(token);
        _ctx.Feature.EnabledToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task WaitForEnabled_completes_on_enable_and_returns_a_token_cancelled_on_disable()
    {
        await _ctx.Feature.InitializeAsync();
        var waiting = _ctx.Feature.WaitForEnabledAsync(CancellationToken.None);
        await Task.Delay(50);
        waiting.IsCompleted.Should().BeFalse();

        await _ctx.SetEnabledAsync(true);
        var token = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        token.IsCancellationRequested.Should().BeFalse();

        await _ctx.SetEnabledAsync(false);
        token.IsCancellationRequested.Should().BeTrue();
        _ctx.Feature.WaitForEnabledAsync(CancellationToken.None).IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task Concurrent_applies_are_single_flighted()
    {
        await _ctx.Feature.InitializeAsync();
        var settings = _ctx.Settings.Current.Clone();
        settings.Enabled = true;
        _ctx.Settings.Save(settings);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => _ctx.Feature.ApplyAsync())));

        _ctx.Feature.State.Should().Be(MediaServerState.On);
        _ctx.Feature.LastError.Should().BeNull();
    }

    [Fact]
    public async Task A_stale_migration_lock_from_a_crash_does_not_block_enabling()
    {
        Directory.CreateDirectory(_ctx.ConfigDir);
        await using (var connection = new SqliteConnection($"Data Source={_ctx.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            Execute(connection, "CREATE TABLE \"__EFMigrationsLock\" (\"Id\" INTEGER NOT NULL CONSTRAINT \"PK___EFMigrationsLock\" PRIMARY KEY, \"Timestamp\" TEXT NOT NULL);");
            Execute(connection, "INSERT INTO \"__EFMigrationsLock\" VALUES (1, '2026-01-01 00:00:00');");
        }

        await _ctx.SetEnabledAsync(true).WaitAsync(TimeSpan.FromSeconds(30));

        _ctx.Feature.State.Should().Be(MediaServerState.On);
    }

    /******************************************************************
     *  Worker nodes
     ******************************************************************/

    [Fact]
    public async Task Worker_nodes_never_run_the_media_server()
    {
        _ctx.Role.IsNodeMode = true;

        await _ctx.SetEnabledAsync(true);

        _ctx.Feature.State.Should().Be(MediaServerState.Off);
        _ctx.Feature.IsNodeRole.Should().BeTrue();
        _ctx.AnyDatabaseFileExists().Should().BeFalse();
    }

    [Fact]
    public async Task Switching_to_node_role_at_runtime_disables_and_switching_back_re_enables()
    {
        await _ctx.SetEnabledAsync(true);
        var token = _ctx.Feature.EnabledToken;

        _ctx.Role.SetNodeMode(true);
        await WaitForState(MediaServerState.Off);
        token.IsCancellationRequested.Should().BeTrue();

        _ctx.Role.SetNodeMode(false);
        await WaitForState(MediaServerState.On);
    }

    /******************************************************************
     *  Environment overrides
     ******************************************************************/

    [Fact]
    public async Task SNACKS_MEDIA_ENABLED_turns_it_on_and_is_never_written_to_the_file()
    {
        EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string>
        {
            ["SNACKS_MEDIA_ENABLED"]            = "true",
            ["SNACKS_MEDIA_MaxSessionsPerAccount"] = "5",
        });
        var store = _ctx.Settings;
        store.ReloadForTests();

        store.Current.Enabled.Should().BeTrue();
        store.Current.MaxSessionsPerAccount.Should().Be(5);
        store.EnvLockedPaths.Should().BeEquivalentTo("enabled", "maxSessionsPerAccount");

        await _ctx.Feature.InitializeAsync();
        _ctx.Feature.IsEnabled.Should().BeTrue();

        // A UI save cannot switch it off, and the file keeps its own value.
        var incoming = store.Current.Clone();
        incoming.Enabled    = false;
        incoming.ServerName = "Den";
        store.Save(incoming);

        store.Current.Enabled.Should().BeTrue();
        store.Current.ServerName.Should().Be("Den");
        var file = await File.ReadAllTextAsync(Path.Combine(_ctx.ConfigDir, MediaServerSettingsStore.FileName));
        file.Should().Contain("\"Enabled\": false").And.Contain("\"MaxSessionsPerAccount\": 3").And.NotContain("EffectiveServerName");
    }

    /******************************************************************
     *  Failures
     ******************************************************************/

    [Fact]
    public async Task An_unusable_storage_path_leaves_the_feature_in_error_without_a_database()
    {
        var blocker = Path.Combine(_ctx.WorkDir, "not-a-directory");
        await File.WriteAllTextAsync(blocker, "x");

        await _ctx.SetEnabledAsync(true, s => s.MetadataPath = blocker);

        _ctx.Feature.State.Should().Be(MediaServerState.Error);
        _ctx.Feature.IsEnabled.Should().BeFalse();
        _ctx.Feature.LastError.Should().Contain("Metadata path");
        _ctx.AnyDatabaseFileExists().Should().BeFalse();

        // Fixing the path and applying again recovers.
        await _ctx.SetEnabledAsync(true, s => s.MetadataPath = "");
        _ctx.Feature.State.Should().Be(MediaServerState.On);
        _ctx.Feature.LastError.Should().BeNull();
    }

    [Fact]
    public void Out_of_range_values_are_rejected_on_save_and_nothing_is_written()
    {
        var incoming = new MediaServerSettings { Enabled = true, MaxSessionsPerAccount = 0, ProbeParallelism = 99 };

        var act = () => _ctx.Settings.Save(incoming);

        act.Should().Throw<ArgumentException>().WithMessage("*Max sessions per account*").WithMessage("*Probe parallelism*");
        File.Exists(Path.Combine(_ctx.ConfigDir, MediaServerSettingsStore.FileName)).Should().BeFalse();
        _ctx.Settings.Current.Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task A_hand_edited_out_of_range_value_falls_back_to_its_default_instead_of_failing()
    {
        Directory.CreateDirectory(_ctx.ConfigDir);
        await File.WriteAllTextAsync(Path.Combine(_ctx.ConfigDir, MediaServerSettingsStore.FileName),
            """{ "Enabled": true, "MaxSessionsPerAccount": -4, "ServerName": "Lounge" }""");

        var settings = _ctx.Settings.ReloadForTests();

        settings.Enabled.Should().BeTrue();
        settings.ServerName.Should().Be("Lounge");
        settings.MaxSessionsPerAccount.Should().Be(new MediaServerSettings().MaxSessionsPerAccount);
    }

    [Fact]
    public async Task Relative_storage_paths_resolve_against_the_work_directory()
    {
        await _ctx.SetEnabledAsync(true, s =>
        {
            s.MetadataPath       = "meta-store";
            s.TranscodeCachePath = Path.Combine("cache", "segments");
        });

        _ctx.Feature.IsEnabled.Should().BeTrue();
        Directory.Exists(Path.Combine(_ctx.WorkDir, "meta-store")).Should().BeTrue();
        Directory.Exists(Path.Combine(_ctx.WorkDir, "cache", "segments")).Should().BeTrue();
    }

    [Fact]
    public async Task Shutdown_cancels_the_enabled_period_without_touching_settings()
    {
        await _ctx.SetEnabledAsync(true);
        var token = _ctx.Feature.EnabledToken;

        await _ctx.Feature.ShutdownAsync();

        token.IsCancellationRequested.Should().BeTrue();
        _ctx.Feature.IsEnabled.Should().BeFalse();
        _ctx.Settings.Current.Enabled.Should().BeTrue();
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private async Task WaitForState(MediaServerState expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (_ctx.Feature.State != expected && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        _ctx.Feature.State.Should().Be(expected);
    }

    private static string? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()?.ToString();
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /******************************************************************
     *  mediaserver.db is the owner's only (on Unix)
     ******************************************************************/

    [Fact]
    public async Task The_media_server_database_and_its_wal_files_are_readable_by_the_owner_only()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var h = await BrowseHarness.StartAsync();
        var path = h.Services.GetRequiredService<MediaServerDatabase>().DatabasePath;
        await using (var db = h.Db()) await db.PlayerUsers.CountAsync();     // the pool holds a connection: -wal and -shm exist
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
        {
            File.Exists(file).Should().BeTrue(file);
            File.GetUnixFileMode(file).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite, file);
        }

        // An existing database (and leftover WAL files) another build created world-readable is narrowed before it is opened.
        var directory = Directory.CreateTempSubdirectory("snacks-feature-mode-").FullName;
        try
        {
            var other = Path.Combine(directory, "mediaserver.db");
            foreach (var file in new[] { other, other + "-wal", other + "-shm" })
            {
                File.WriteAllBytes(file, []);
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
            MediaServerDatabase.RestrictFileModes(other);
            foreach (var file in new[] { other, other + "-wal", other + "-shm" })
                File.GetUnixFileMode(file).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite, file);
            var fresh = Path.Combine(directory, "sub", "mediaserver.db");
            MediaServerDatabase.RestrictFileModes(fresh);
            File.GetUnixFileMode(fresh).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite, "created 0600 before SQLite opens it");
            new FileInfo(fresh).Length.Should().Be(0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary> Every tuning setting's range (token lifetimes, PIN renewal, token budget, PIN lockout, lease, stalls, node wait), and the PIN renewal playing window's. </summary>
    public static TheoryData<string, int, int> TuningRanges => new()
    {
        { nameof(MediaServerSettings.AccessTokenLifetimeMinutes), 3, 10_080 },
        { nameof(MediaServerSettings.PinRenewedTokenLifetimeMinutes), 3, 1440 },
        { nameof(MediaServerSettings.PinRenewalHorizonHours), 1, 168 },
        { nameof(MediaServerSettings.TokenRequestBurst), 1, 1000 },
        { nameof(MediaServerSettings.TokenRequestRefillSeconds), 1, 3600 },
        { nameof(MediaServerSettings.PinLockoutFreeFailures), 0, 20 },
        { nameof(MediaServerSettings.PinLockoutInitialSeconds), 1, 3600 },
        { nameof(MediaServerSettings.PinLockoutMaxMinutes), 1, 1440 },
        { nameof(MediaServerSettings.PlaybackLeaseSeconds), 30, 600 },
        { nameof(MediaServerSettings.PlaybackStallTimeoutSeconds), 10, 600 },
        { nameof(MediaServerSettings.PlaybackLeadGraceSeconds), 0, 1800 },
        { nameof(MediaServerSettings.ClusterNodeSegmentTimeoutSeconds), 5, 300 },
        { nameof(MediaServerSettings.PinRenewalPlayingWindowMinutes), 1, 120 },
    };

    private static MediaServerSettings With(string name, int value)
    {
        var settings = new MediaServerSettings();
        if (name == nameof(MediaServerSettings.PinLockoutInitialSeconds)) settings.PinLockoutMaxMinutes = 1440;   // the first lock may be up to the longest
        typeof(MediaServerSettings).GetProperty(name)!.SetValue(settings, value);
        return settings;
    }

    [Theory]
    [MemberData(nameof(TuningRanges))]
    public void Every_tuning_setting_is_valid_on_both_edges_of_its_range_and_refused_one_past_each_with_the_error_on_its_field(string name, int min, int max)
    {
        var field = JsonNamingPolicy.CamelCase.ConvertName(name);
        foreach (var value in new[] { min, max })
        {
            With(name, value).Validate().Should().BeEmpty($"{name} = {value} is on the edge of its range");
            With(name, value).ValidateFields().Should().BeEmpty();
        }
        foreach (var value in new[] { min - 1, max + 1 })
        {
            With(name, value).Validate().Should().ContainSingle($"{name} = {value} is one past its range");
            With(name, value).ValidateFields().Should().ContainSingle().Which.Key.Should().Be(field);
            With(name, value).ValidateFields()[field].Should().Contain($"between {min} and {max}");
        }
    }

    [Fact]
    public void The_longest_pin_lock_is_never_shorter_than_the_first()
    {
        var settings = new MediaServerSettings { PinLockoutInitialSeconds = 61, PinLockoutMaxMinutes = 1 };
        settings.ValidateFields().Should().ContainSingle().Which.Key.Should().Be("pinLockoutMaxMinutes");
        new MediaServerSettings { PinLockoutInitialSeconds = 60, PinLockoutMaxMinutes = 1 }.Validate().Should().BeEmpty("a minute is the first lock");
    }

    [Fact]
    public void The_tuning_settings_default_to_their_options_defaults_and_binding_the_defaults_changes_nothing()
    {
        var s = new MediaServerSettings();
        s.Validate().Should().BeEmpty();
        var accounts = new PlayerAccountOptions();
        TimeSpan.FromMinutes(s.AccessTokenLifetimeMinutes).Should().Be(accounts.AccessTokenLifetime).And.Be(TimeSpan.FromHours(12));
        TimeSpan.FromMinutes(s.PinRenewedTokenLifetimeMinutes).Should().Be(accounts.RenewedAccessTokenLifetime).And.Be(TimeSpan.FromMinutes(30));
        TimeSpan.FromHours(s.PinRenewalHorizonHours).Should().Be(accounts.PinRenewalHorizon).And.Be(TimeSpan.FromHours(24));
        s.TokenRequestBurst.Should().Be(accounts.TokenRequestBurst).And.Be(10);
        TimeSpan.FromSeconds(s.TokenRequestRefillSeconds).Should().Be(accounts.TokenRequestRefill).And.Be(TimeSpan.FromSeconds(6));
        var throttle = new AttemptThrottleOptions();
        s.PinLockoutFreeFailures.Should().Be(throttle.FreeFailures).And.Be(3);
        TimeSpan.FromSeconds(s.PinLockoutInitialSeconds).Should().Be(throttle.InitialLock).And.Be(TimeSpan.FromSeconds(5));
        TimeSpan.FromMinutes(s.PinLockoutMaxMinutes).Should().Be(throttle.MaxLock).And.Be(TimeSpan.FromMinutes(15));
        TimeSpan.FromSeconds(s.PlaybackLeaseSeconds).Should().Be(new PlaybackSessionOptions().Lease).And.Be(TimeSpan.FromSeconds(60));
        TimeSpan.FromSeconds(s.PlaybackStallTimeoutSeconds).Should().Be(new PlaybackEngineOptions().StallTimeout).And.Be(TimeSpan.FromSeconds(30));
        ((double)s.PlaybackLeadGraceSeconds).Should().Be(new PlaybackEngineOptions().LeadGraceSeconds).And.Be(120);
        TimeSpan.FromSeconds(s.ClusterNodeSegmentTimeoutSeconds).Should().Be(new RemoteChunkExecutorOptions().StallMargin).And.Be(TimeSpan.FromSeconds(10));
        s.ArtworkPrerenderEnabled.Should().BeTrue();

        using var work = new TempWorkDir();
        var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
        MediaServerTuning.Bind(new PlayerAccountOptions(), store).Should().BeEquivalentTo(new PlayerAccountOptions());
        MediaServerTuning.BindPinLockout(new AttemptThrottleOptions(), store).Should().BeEquivalentTo(new AttemptThrottleOptions());
        MediaServerTuning.Bind(new PlaybackSessionOptions(), store).Should().BeEquivalentTo(new PlaybackSessionOptions());
        MediaServerTuning.Bind(new PlaybackEngineOptions(), store).Should().BeEquivalentTo(new PlaybackEngineOptions());
        MediaServerTuning.Bind(new RemoteChunkExecutorOptions(), store).Should().BeEquivalentTo(new RemoteChunkExecutorOptions());
    }

    [Fact]
    public void A_saved_setting_reaches_the_bound_options_at_once_and_only_what_changed_is_written()
    {
        using var work = new TempWorkDir();
        var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
        var accounts = MediaServerTuning.Bind(new PlayerAccountOptions(), store);
        var pin = MediaServerTuning.BindPinLockout(new AttemptThrottleOptions(), store);
        var sessions = MediaServerTuning.Bind(new PlaybackSessionOptions(), store);
        var engine = MediaServerTuning.Bind(new PlaybackEngineOptions(), store);
        var remote = MediaServerTuning.Bind(new RemoteChunkExecutorOptions(), store);
        engine.StallTimeout = TimeSpan.FromSeconds(77);                   // a host's own value: no save of its setting touches it

        var next = store.Current.Clone();
        next.AccessTokenLifetimeMinutes = 3;
        next.PinRenewedTokenLifetimeMinutes = 4;
        next.PinRenewalHorizonHours = 2;
        next.TokenRequestBurst = 2;
        next.TokenRequestRefillSeconds = 30;
        next.PinLockoutFreeFailures = 1;
        next.PinLockoutInitialSeconds = 30;
        next.PinLockoutMaxMinutes = 2;
        next.PlaybackLeaseSeconds = 45;
        next.PlaybackLeadGraceSeconds = 0;
        next.ClusterNodeSegmentTimeoutSeconds = 40;
        store.Save(next);

        accounts.AccessTokenLifetime.Should().Be(TimeSpan.FromMinutes(3));
        accounts.RenewedAccessTokenLifetime.Should().Be(TimeSpan.FromMinutes(4));
        accounts.PinRenewalHorizon.Should().Be(TimeSpan.FromHours(2));
        accounts.TokenRequestBurst.Should().Be(2);
        accounts.TokenRequestRefill.Should().Be(TimeSpan.FromSeconds(30));
        (pin.FreeFailures, pin.InitialLock, pin.MaxLock).Should().Be((1, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)));
        sessions.Lease.Should().Be(TimeSpan.FromSeconds(45));
        engine.LeadGraceSeconds.Should().Be(0);
        engine.StallTimeout.Should().Be(TimeSpan.FromSeconds(77), "its setting did not change: the host's value stays");
        remote.StallMargin.Should().Be(TimeSpan.FromSeconds(40));

        next = store.Current.Clone();
        next.PlaybackStallTimeoutSeconds = 90;
        store.Save(next);
        engine.StallTimeout.Should().Be(TimeSpan.FromSeconds(90), "now its setting changed");
        accounts.AccessTokenLifetime.Should().Be(TimeSpan.FromMinutes(3), "the second save left it as the first made it");
    }

    [Fact]
    public void An_environment_value_sets_a_setting_and_pins_it_and_one_out_of_range_falls_back_to_its_default()
    {
        using var work = new TempWorkDir();
        try
        {
            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string>
            {
                ["SNACKS_MEDIA_AccessTokenLifetimeMinutes"] = "3",
                ["SNACKS_MEDIA_PinRenewedTokenLifetimeMinutes"] = "3",
                ["SNACKS_MEDIA_ArtworkPrerenderEnabled"] = "false",
                ["SNACKS_MEDIA_PlaybackLeaseSeconds"] = "29",
            });
            var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
            store.Current.AccessTokenLifetimeMinutes.Should().Be(3);
            store.Current.PinRenewedTokenLifetimeMinutes.Should().Be(3);
            store.Current.ArtworkPrerenderEnabled.Should().BeFalse();
            store.Current.PlaybackLeaseSeconds.Should().Be(60, "29 s is below the range: the default, with a warning, never a failed start");
            store.EnvLockedPaths.Should().Contain(["accessTokenLifetimeMinutes", "pinRenewedTokenLifetimeMinutes", "artworkPrerenderEnabled"]);
            var accounts = MediaServerTuning.Bind(new PlayerAccountOptions(), store);
            accounts.AccessTokenLifetime.Should().Be(TimeSpan.FromMinutes(3), "the 3 min sign-in a live PIN-lock check needs");
            accounts.RenewedAccessTokenLifetime.Should().Be(TimeSpan.FromMinutes(3));
        }
        finally
        {
            EnvConfigOverrides.SetEnvironmentForTesting(null);
        }
    }

    /******************************************************************
     *  The control panel
     ******************************************************************/

    [Fact]
    public void The_settings_pane_has_a_field_for_every_tuning_setting_with_the_servers_range_and_shows_errors_inline()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Snacks.sln"))) root = root.Parent;
        var view = File.ReadAllText(Path.Combine(root!.FullName, "Snacks", "Views", "MediaServer", "_MediaServerSettings.cshtml"));
        var pane = File.ReadAllText(Path.Combine(root.FullName, "Snacks", "wwwroot", "js", "settings", "panels", "media-server-panel.js"));
        var api  = File.ReadAllText(Path.Combine(root.FullName, "Snacks", "wwwroot", "js", "media-server", "api.js"));
        foreach (var row in TuningRanges)
        {
            var name = (string)row[0];
            var (min, max) = ((int)row[1], (int)row[2]);
            var id = "mediaServer" + name;
            var input = Regex.Match(view, $"<input[^>]*id=\"{id}\"[^>]*>");
            input.Success.Should().BeTrue($"a field for {name}");
            input.Value.Should().Contain($"min=\"{min}\"").And.Contain($"max=\"{max}\"", $"{name}'s field has the server's range");
            pane.Should().Contain($"{JsonNamingPolicy.CamelCase.ConvertName(name)}:").And.Contain($"'{id}'");
        }
        foreach (var name in new[] { nameof(MediaServerSettings.PinRenewalRequiresPlaying), nameof(MediaServerSettings.PinRenewalCapToRuntime), nameof(MediaServerSettings.ArtworkPrerenderEnabled) })
        {
            view.Should().Contain($"id=\"mediaServer{name}\"", $"a switch for {name}");
            pane.Should().Contain($"'mediaServer{name}'");
        }
        pane.Should().Contain("invalid-feedback").And.Contain("is-invalid").And.Contain("fieldErrors").And.Contain("validateForm()");
        api.Should().Contain("err.fieldErrors");
    }

    [Fact]
    public void A_save_is_refused_beside_a_submitted_value_that_breaks_a_rule_against_an_environment_value_and_never_for_two_environment_values()
    {
        // The longest lock comes from the environment (1 min, valid alone); the submitted first lock (120 s) breaks the rule between them: the
        // administrator's value is the one to change — refused beside it, naming the variable. When the environment sets both, nothing a save
        // submits takes part: it is not refused, and the server runs the default of the setting the error names, with a warning.
        using var work = new TempWorkDir();
        try
        {
            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string> { ["SNACKS_MEDIA_PinLockoutMaxMinutes"] = "1" });
            // A save is judged against the values the server runs (its store's Current), not raw environment text.
            var runs = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
            runs.Current.PinLockoutMaxMinutes.Should().Be(1, "the environment's longest lock is in effect");
            var submitted = new MediaServerSettings { PinLockoutInitialSeconds = 120 };
            var check = runs.CheckForSave(submitted);
            check.FieldErrors.Keys.Should().BeEquivalentTo(new[] { "pinLockoutInitialSeconds" });
            check.FieldErrors["pinLockoutInitialSeconds"].Should().Contain("SNACKS_MEDIA_PinLockoutMaxMinutes");
            runs.CheckForSave(new MediaServerSettings { PinLockoutInitialSeconds = 60 }).Errors.Should().BeEmpty("60 s fits a 1 min longest lock");

            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string>
            {
                ["SNACKS_MEDIA_PinLockoutMaxMinutes"] = "1",
                ["SNACKS_MEDIA_PinLockoutInitialSeconds"] = "120",
            });
            var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
            store.CheckForSave(new MediaServerSettings()).Errors.Should().BeEmpty("only environment values take part");
            (store.Current.PinLockoutInitialSeconds, store.Current.PinLockoutMaxMinutes).Should().Be((120, 15), "the longest lock, which the error names, runs its default");
            store.EnvWarnings.Should().ContainSingle().Which.Should().Be(
                new MediaServerEnvWarning("SNACKS_MEDIA_PinLockoutMaxMinutes", "pinLockoutMaxMinutes", "1", "Longest PIN lock must be at least the first lock.", 15));
            store.Save(store.Current.Clone()).ServerName.Should().Be("", "a save goes through");
        }
        finally
        {
            EnvConfigOverrides.SetEnvironmentForTesting(null);
        }
    }

    /******************************************************************
     *  An invalid file is reset where its error points; a reload reaches the options
     ******************************************************************/

    [Theory]
    [InlineData(600, 5, 600, 15)]           // the longest lock (named) reset: 15 min fits the 10 min first lock, which stays
    [InlineData(3600, 10, 5, 15)]           // its default does not fit 1 h: the rule's other setting is reset then
    public void An_invalid_settings_file_is_reset_at_the_setting_its_error_names(int initial, int longest, int initialAfter, int longestAfter)
    {
        // The setting the error names is reset — not the first property in declaration order whose reset lowers the error count (that would
        // be the first lock, declared first, never the longest lock the error names). A valid setting beside them is kept.
        using var work = new TempWorkDir();
        new ConfigFileService(new FileService()).Save(MediaServerSettingsStore.FileName,
                                                      new MediaServerSettings { PinLockoutInitialSeconds = initial, PinLockoutMaxMinutes = longest, AccessTokenLifetimeMinutes = 30 });
        var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
        (store.Current.PinLockoutInitialSeconds, store.Current.PinLockoutMaxMinutes).Should().Be((initialAfter, longestAfter));
        store.Current.AccessTokenLifetimeMinutes.Should().Be(30, "a valid setting is kept");
        store.EnvWarnings.Should().BeEmpty("nothing came from the environment");
    }

    [Fact]
    public void A_reload_reaches_the_options_bound_to_the_settings()
    {
        // The bound options must follow Current, and Reload must raise a change: options following Saved only go stale while Current changes.
        using var work = new TempWorkDir();
        var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
        var accounts = MediaServerTuning.Bind(new PlayerAccountOptions(), store);
        var lease = MediaServerTuning.Bind(new Snacks.MediaServer.Playback.Sessions.PlaybackSessionOptions(), store);
        var saved = 0;
        store.Saved += () => Interlocked.Increment(ref saved);
        new ConfigFileService(new FileService()).Save(MediaServerSettingsStore.FileName, new MediaServerSettings { AccessTokenLifetimeMinutes = 5, PlaybackLeaseSeconds = 45 });
        store.ReloadForTests().AccessTokenLifetimeMinutes.Should().Be(5);
        saved.Should().Be(1, "a reload is announced like a save");
        accounts.AccessTokenLifetime.Should().Be(TimeSpan.FromMinutes(5));
        lease.Lease.Should().Be(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void The_pin_renewal_horizon_is_described_as_a_limit_on_renewals_never_as_how_often_the_pin_is_asked()
    {
        // The field said "Ask for the PIN at least every (hours)"; it bounds chains of renewals only — a sign-in with the PIN lasts the sign-in
        // lifetime (up to 7 days), whatever the horizon.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Snacks.sln"))) root = root.Parent;
        var view = File.ReadAllText(Path.Combine(root!.FullName, "Snacks", "Views", "MediaServer", "_MediaServerSettings.cshtml"));
        var help = File.ReadAllText(Path.Combine(root.FullName, "Snacks", "wwwroot", "docs", "index.html"));
        view.Should().NotContain("Ask for the PIN at least every");
        var field = System.Text.RegularExpressions.Regex.Match(view, "for=\"mediaServerPinRenewalHorizonHours\">([^<]+)</label>[\\s\\S]*?<div class=\"form-text\">([^<]+)</div>");
        field.Success.Should().BeTrue();
        field.Groups[1].Value.Should().Contain("Renew");
        field.Groups[2].Value.Should().Contain("limits renewals only").And.Contain("sign-in lifetime");
        help.Should().Contain("It bounds renewals only: a sign-in with the PIN itself lasts <code>AccessTokenLifetimeMinutes</code>");
    }

    [Fact]
    public void The_settings_range_table_matches_the_servers_validation_for_every_setting()
    {
        foreach (var (name, (min, max)) in Ranges)
        {
            var field = Camel(name);
            foreach (var (value, valid) in new[] { (min, true), (max, true), (min - 1, false), (max + 1, false) })
            {
                if (name == nameof(MediaServerSettings.DefaultScanIntervalMinutes) && value == min - 1) continue;   // 4: below the range, 0 is manual
                var settings = new MediaServerSettings { PinLockoutMaxMinutes = 1440 };
                typeof(MediaServerSettings).GetProperty(name)!.SetValue(settings, value);
                settings.ValidateFields().ContainsKey(field).Should().Be(!valid, $"{name} = {value}");
            }
        }
        foreach (var (name, value) in BadText)
        {
            var settings = new MediaServerSettings();
            typeof(MediaServerSettings).GetProperty(name)!.SetValue(settings, value);
            settings.ValidateFields().Should().ContainKey(Camel(name), $"{name} = {value} breaks its rule");
        }
    }

    [Fact]
    public void An_environment_longest_lock_refuses_a_longer_first_lock_naming_itself()
    {
        using var work = new TempWorkDir();
        try
        {
            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string> { ["SNACKS_MEDIA_PinLockoutMaxMinutes"] = "10" });
            var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
            store.Current.PinLockoutMaxMinutes.Should().Be(10);
            var refused = store.CheckForSave(new MediaServerSettings { PinLockoutInitialSeconds = 1000 });
            refused.FieldErrors.Keys.Should().BeEquivalentTo(new[] { "pinLockoutInitialSeconds" });
            refused.FieldErrors["pinLockoutInitialSeconds"].Should().Contain("SNACKS_MEDIA_PinLockoutMaxMinutes=10").And.Contain("the server runs 10");
            store.CheckForSave(new MediaServerSettings { PinLockoutInitialSeconds = 600 }).Errors.Should().BeEmpty();
            store.Invoking(s => s.Save(new MediaServerSettings { PinLockoutInitialSeconds = 1000 })).Should().Throw<ArgumentException>()
                 .WithMessage("*SNACKS_MEDIA_PinLockoutMaxMinutes=10*");
        }
        finally
        {
            EnvConfigOverrides.SetEnvironmentForTesting(null);
        }
    }

    [Fact]
    public void An_environment_value_that_breaks_a_rule_against_a_saved_value_at_load_yields_first_and_the_saved_value_is_kept_when_that_is_enough()
    {
        // At load, a rule between a saved value and an environment value: the environment value yields (it runs its default, warned) — the
        // saved value is replaced only when that is not enough, and an environment value that fits once it is goes back in force.
        using var work = new TempWorkDir();
        try
        {
            new ConfigFileService(new FileService()).Save(MediaServerSettingsStore.FileName, new MediaServerSettings { PinLockoutMaxMinutes = 30 });
            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string> { ["SNACKS_MEDIA_PinLockoutInitialSeconds"] = "3000" });
            var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
            (store.Current.PinLockoutInitialSeconds, store.Current.PinLockoutMaxMinutes).Should().Be((5, 30), "the saved 30 min is kept; 3000 s yields");
            store.EnvWarnings.Should().ContainSingle().Which.Should().Be(
                new MediaServerEnvWarning("SNACKS_MEDIA_PinLockoutInitialSeconds", "pinLockoutInitialSeconds", "3000", "Longest PIN lock must be at least the first lock.", 5));

            // A saved first lock longer than an environment longest lock allows, even at its default: the saved value goes (logged), and the
            // environment value, which then fits, stays in force (it is not reset as well).
            new ConfigFileService(new FileService()).Save(MediaServerSettingsStore.FileName, new MediaServerSettings { PinLockoutInitialSeconds = 1000, PinLockoutMaxMinutes = 60 });
            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string> { ["SNACKS_MEDIA_PinLockoutMaxMinutes"] = "10" });
            var other = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
            (other.Current.PinLockoutInitialSeconds, other.Current.PinLockoutMaxMinutes).Should().Be((5, 10));
            other.EnvWarnings.Should().BeEmpty("the environment value is in force");
            other.CheckForSave(other.Current.Clone()).Errors.Should().BeEmpty("the pane's values save");
        }
        finally
        {
            EnvConfigOverrides.SetEnvironmentForTesting(null);
        }
    }

    /******************************************************************
     *  The free-failures text
     ******************************************************************/

    [Fact]
    public void The_wrong_pins_before_a_lock_field_says_what_0_and_1_do()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Snacks.sln"))) root = root.Parent;
        var view = File.ReadAllText(Path.Combine(root!.FullName, "Snacks", "Views", "MediaServer", "_MediaServerSettings.cshtml"));
        var field = System.Text.RegularExpressions.Regex.Match(view, "id=\"mediaServerPinLockoutFreeFailures\"[^>]*>\\s*<div class=\"form-text\">([^<]+)</div>");
        field.Success.Should().BeTrue();
        field.Groups[1].Value.Should().Contain("0 and 1 both lock at the first wrong PIN", "0 free failures behaves as 1; the help says so");
        field.Groups[1].Value.Should().Contain("Default 3");
    }
}
