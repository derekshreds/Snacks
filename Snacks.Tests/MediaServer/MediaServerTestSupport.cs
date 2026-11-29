using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Core;
using Serilog.Events;
using SkiaSharp;
using Snacks.MediaServer;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Snacks.Services;
using Snacks.Tests.MediaServer.Catalog;
using Snacks.Tests.MediaServer.Playback;
using Xunit;

namespace Snacks.Tests.MediaServer;

/******************************************************************
 *  Test support for the media server module.
 *
 *  Every class that uses these helpers sets SNACKS_WORK_DIR, so it must
 *  join [Collection("EnvConfigOverrides")] (serialized with the other
 *  env-mutating tests).
 ******************************************************************/

/// <summary> Cluster role stand-in so tests never construct the full ClusterService graph. </summary>
internal sealed class FakeClusterRoleSource : IClusterRoleSource
{
    public bool IsNodeMode { get; set; }

    public event Action? RoleChanged;

    /// <summary> Changes the role and raises <see cref="RoleChanged"/> like ClusterService.ConfigApplied. </summary>
    public void SetNodeMode(bool nodeMode)
    {
        IsNodeMode = nodeMode;
        RoleChanged?.Invoke();
    }
}

/// <summary>
///     A temporary work directory installed as <c>SNACKS_WORK_DIR</c> plus a service provider with the
///     transcoder singletons the module needs and <c>AddSnacksMediaServer()</c>. Disposing restores the
///     environment and deletes the directory.
/// </summary>
internal sealed class MediaServerTestContext : IDisposable
{
    private readonly string? _priorWorkDir;
    private readonly string? _priorApiKey;

    public MediaServerTestContext(Action<IServiceCollection>? configure = null)
    {
        WorkDir       = Directory.CreateTempSubdirectory("snacks-media-").FullName;
        _priorWorkDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR");
        _priorApiKey  = Environment.GetEnvironmentVariable("SNACKS_API_KEY");
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", WorkDir);
        Environment.SetEnvironmentVariable("SNACKS_API_KEY", null);

        var services = new ServiceCollection();
        AddTranscoderBasics(services, Role);
        configure?.Invoke(services);
        services.AddSnacksMediaServer();
        Services = services.BuildServiceProvider();
    }

    public string WorkDir { get; }

    public string ConfigDir => Path.Combine(WorkDir, "config");

    public string DatabasePath => Path.Combine(ConfigDir, MediaServerPaths.DatabaseFileName);

    public string DefaultMetadataPath => Path.Combine(ConfigDir, "media-metadata");

    public string DefaultTranscodeCachePath => Path.Combine(WorkDir, "transcode-cache");

    public FakeClusterRoleSource Role { get; } = new();

    public ServiceProvider Services { get; }

    public MediaServerFeature Feature => Services.GetRequiredService<MediaServerFeature>();

    public MediaServerSettingsStore Settings => Services.GetRequiredService<MediaServerSettingsStore>();

    public AuthService AdminAuth => Services.GetRequiredService<AuthService>();

    /// <summary> Registers what Program.cs provides to the module, with a fake cluster role. </summary>
    public static void AddTranscoderBasics(IServiceCollection services, IClusterRoleSource role)
    {
        services.AddSingleton<FileService>();
        services.AddSingleton<ConfigFileService>();
        services.AddSingleton<AuthService>();
        services.AddSingleton(role);
        // Module hosts in tests never run the startup encoder micro-benchmark (tests that need it run it themselves).
        services.AddSingleton(new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderOptions { BenchmarkWhenEnabled = false });
    }

    /// <summary> Saves <c>enabled</c> (keeping the other settings) and applies it. </summary>
    public async Task SetEnabledAsync(bool enabled, Action<MediaServerSettings>? edit = null)
    {
        var settings = Settings.Current.Clone();
        settings.Enabled = enabled;
        edit?.Invoke(settings);
        Settings.Save(settings);
        await Feature.InitializeAsync();
    }

    /// <summary> Whether any mediaserver.db file (main, WAL or shared memory) exists. </summary>
    public bool AnyDatabaseFileExists()
        => File.Exists(DatabasePath) || File.Exists(DatabasePath + "-wal") || File.Exists(DatabasePath + "-shm");

    /// <summary> Turns on control-panel sign-in with a password. </summary>
    public void EnableAdminAuth() => AdminAuth.UpdateConfig(enabled: true, username: "admin", newPassword: "correct horse battery");

    public void Dispose()
    {
        try { Services.Dispose(); } catch { /* best effort */ }
        SqliteConnection.ClearAllPools();
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", _priorWorkDir);
        Environment.SetEnvironmentVariable("SNACKS_API_KEY", _priorApiKey);
        try { Directory.Delete(WorkDir, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary>
///     A real Kestrel host on a loopback port wired like Program.cs (encoding guard → routing → AuthMiddleware →
///     controllers) with the Snacks controllers as an application part and the media server module.
///     The test project has no TestServer/WebApplicationFactory package, so requests go over loopback
///     (which is a local client for the remote gate).
/// </summary>
internal sealed class MediaServerWebHost : IAsyncDisposable
{
    private MediaServerWebHost(WebApplication app, string baseAddress)
    {
        App    = app;
        Client = new HttpClient { BaseAddress = new Uri(baseAddress) };
        // The control-panel client sends what the control panel's script sends (api.js): unsafe media-server admin requests need
        // it, a JSON body or the API key (the cross-site guard; tested on its own with a bare client).
        Client.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
    }

    public WebApplication App { get; }

    public HttpClient Client { get; }

    public IServiceProvider Services => App.Services;

    /// <summary> Builds and starts the host. Call inside a <see cref="TempWorkDir"/> scope. </summary>
    public static async Task<MediaServerWebHost> StartAsync(IClusterRoleSource role, Action<IServiceCollection>? configure = null, string url = "http://127.0.0.1:0")
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.WebHost.UseUrls(url);
        builder.Logging.ClearProviders();

        builder.Services.AddControllersWithViews()
            .AddApplicationPart(typeof(AuthMiddleware).Assembly)
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.PropertyNamingPolicy        = JsonNamingPolicy.CamelCase;
                options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
            });
        builder.Services.AddSignalR();
        MediaServerTestContext.AddTranscoderBasics(builder.Services, role);
        configure?.Invoke(builder.Services);
        builder.Services.AddSnacksMediaServer();

        var app = builder.Build();
        app.UseRequestEncodingGuard();
        app.UseRouting();
        app.UseMiddleware<AuthMiddleware>();
        app.MapControllerRoute(name: "default", pattern: "{controller=Home}/{action=Index}/{id?}");
        app.MapControllers();

        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new MediaServerWebHost(app, address);
    }

    /// <summary> Every routed endpoint the host maps. </summary>
    public IReadOnlyList<RouteEndpoint> RouteEndpoints
        => ((IEndpointRouteBuilder)App).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToList();

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }
}

/// <summary> SNACKS_WORK_DIR scope for tests that build their own host. </summary>
internal sealed class TempWorkDir : IDisposable
{
    private readonly string? _priorWorkDir;
    private readonly string? _priorApiKey;

    public TempWorkDir()
    {
        Path          = Directory.CreateTempSubdirectory("snacks-media-host-").FullName;
        _priorWorkDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR");
        _priorApiKey  = Environment.GetEnvironmentVariable("SNACKS_API_KEY");
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", Path);
        Environment.SetEnvironmentVariable("SNACKS_API_KEY", null);
    }

    public string Path { get; }

    public string ConfigDir => System.IO.Path.Combine(Path, "config");

    public string DatabasePath => System.IO.Path.Combine(ConfigDir, MediaServerPaths.DatabaseFileName);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", _priorWorkDir);
        Environment.SetEnvironmentVariable("SNACKS_API_KEY", _priorApiKey);
        DeleteTree(Path);
    }

    /// <summary>
    ///     Deletes <paramref name="path"/> until it is gone (at most 2 s). Background work of a host that was just stopped
    ///     can still create a file while the tree is being deleted (a fire-and-forget task opening the database makes an empty
    ///     <c>mediaserver.db</c>); the folder holding it then cannot be removed and was left in the temp folder for good. Once the
    ///     tree is gone nothing recreates it: SQLite never creates folders, and the encoder registry saves nothing once disposed.
    /// </summary>
    internal static void DeleteTree(string path)
    {
        for (var attempt = 0; attempt < 40 && Directory.Exists(path); attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }
}

/// <summary> A migrated mediaserver.db on a temp file (no pooling), for schema/behaviour tests. </summary>
internal sealed class TempMediaDatabase : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("snacks-mediadb-").FullName;

    public TempMediaDatabase() : this([]) { }

    /// <summary> A migrated database whose contexts also run <paramref name="extraInterceptors"/> (e.g. a write counter). </summary>
    public TempMediaDatabase(params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] extraInterceptors)
    {
        DatabasePath = Path.Combine(_directory, "mediaserver.db");
        Options = new DbContextOptionsBuilder<MediaServerDbContext>()
            .UseSqlite($"Data Source={DatabasePath};Pooling=False")
            .AddInterceptors(new MediaServerConnectionInterceptor())
            .AddInterceptors(extraInterceptors)
            .Options;
        using var context = CreateContext();
        context.Database.Migrate();
    }

    public string DatabasePath { get; }

    public DbContextOptions<MediaServerDbContext> Options { get; }

    public MediaServerDbContext CreateContext() => new(Options);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary>
///     Authenticator stand-in: accepts <see cref="AccessToken"/> (as user 7 on device 3) and
///     <see cref="RefreshToken"/> (device 3), records every call.
/// </summary>
internal sealed class FakePlayerAuthenticator : IPlayerAuthenticator
{
    public static readonly string AccessToken  = PlayerTokenFormat.AccessTokenPrefix + "valid-access-token-0123456789";
    public static readonly string RefreshToken = PlayerTokenFormat.RefreshTokenPrefix + "valid-refresh-token-0123456789";

    public List<string> Calls { get; } = new();

    public ValueTask<PlayerPrincipal?> AuthenticateDeviceAsync(string refreshToken, HttpContext context, CancellationToken cancellationToken)
    {
        Calls.Add("device:" + refreshToken);
        return ValueTask.FromResult(refreshToken == RefreshToken
            ? new PlayerPrincipal { AuthClass = PlayerAuthClass.Device, UserId = 7, DeviceId = 3, HouseholdScoped = true }
            : null);
    }

    public ValueTask<PlayerPrincipal?> AuthenticateAccessAsync(string accessToken, HttpContext context, CancellationToken cancellationToken)
    {
        Calls.Add("access:" + accessToken);
        return ValueTask.FromResult(accessToken == AccessToken
            ? new PlayerPrincipal { AuthClass = PlayerAuthClass.Access, UserId = 7, DeviceId = 3, AccessTokenId = 11 }
            : null);
    }
}

/// <summary>
///     Runs alone. Its classes time SQLite's connection pool, start hosts and swap Serilog's global logger; a parallel class clearing
///     every pool (<c>SqliteConnection.ClearAllPools</c> in the test hosts' disposal) or swapping the logger would break their
///     preconditions or take their log events.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlitePoolCollection
{
    /// <summary> The collection's name. </summary>
    public const string Name = "SQLite pool";
}

/// <summary>
///     Captures Serilog events WITH their level (the module logs through the static <c>Log</c>) while installed as
///     <c>Log.Logger</c>. Used only inside <see cref="SqlitePoolCollection"/>, which runs alone.
/// </summary>
internal sealed class LevelCapture : ILogEventSink
{
    public ConcurrentQueue<LogEvent> Events { get; } = new();

    public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);

    /// <summary> The rendered messages of the events at <paramref name="level"/> whose text contains <paramref name="text"/>. </summary>
    public List<string> At(LogEventLevel level, string text)
        => Events.Where(e => e.Level == level).Select(e => e.RenderMessage()).Where(m => m.Contains(text, StringComparison.Ordinal)).ToList();

    /// <summary>
    ///     Every event whose "Level: message" contains <paramref name="text"/>, shown as "Level [SourceContext]: message" (a failure
    ///     prints the logger's category too; the filter matches the level and message only).
    /// </summary>
    public List<string> Any(string text)
        => Events.Where(e => $"{e.Level}: {e.RenderMessage()}".Contains(text, StringComparison.Ordinal))
                 .Select(e => $"{e.Level} [{Catalog.CapturingSerilogSink.SourceOf(e) ?? "(none)"}]: {e.RenderMessage()}").ToList();

    /// <summary> Installs a capturing global logger (Verbose); disposing restores the previous one. </summary>
    public static IDisposable Install(out LevelCapture capture)
    {
        var previous = Serilog.Log.Logger;
        var sink = new LevelCapture();
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        capture = sink;
        return new Restore(previous);
    }

    private sealed class Restore(Serilog.ILogger previous) : IDisposable
    {
        public void Dispose() => Serilog.Log.Logger = previous;
    }
}

/// <summary>
///     The media server settings' value rules as a table: every whole-number setting's range (the server's, checked against
///     <see cref="MediaServerSettings"/> by a test), every text setting with a value that breaks its rule, and every <c>SNACKS_MEDIA_*</c>
///     setting with each value the server cannot use.
/// </summary>
internal static class MediaSettingsTable
{
    internal static string Camel(string name) => JsonNamingPolicy.CamelCase.ConvertName(name);

    /// <summary> Every whole-number setting's range (the server's, <see cref="MediaServerSettings"/>'s <c>Check</c>; verified below). </summary>
    internal static readonly Dictionary<string, (int Min, int Max)> Ranges = new()
    {
        [nameof(MediaServerSettings.MaxSessionsPerAccount)]            = (1, 50),
        [nameof(MediaServerSettings.TranscodeThroughputPercent)]       = (10, 100),
        [nameof(MediaServerSettings.TranscodeCacheMaxGb)]              = (1, 100_000),
        [nameof(MediaServerSettings.PlaybackLocalMaxConcurrency)]      = (1, 16),
        [nameof(MediaServerSettings.PlaybackLocalMaxCopyRuns)]         = (1, 64),
        [nameof(MediaServerSettings.PlaybackLocalMaxResidentRuns)]     = (1, 4096),
        [nameof(MediaServerSettings.PlaybackLeaseWaitSeconds)]         = (0, 1800),
        [nameof(MediaServerSettings.PlaybackEgressLimitMbps)]          = (0, 100_000),
        [nameof(MediaServerSettings.ArtworkCacheMaxMb)]                = (64, 1_048_576),
        [nameof(MediaServerSettings.TrickplayCacheMaxGb)]              = (1, 100_000),
        [nameof(MediaServerSettings.PreviewCacheMaxGb)]                = (1, 100_000),
        [nameof(MediaServerSettings.MediaJobConcurrency)]              = (1, 4),
        [nameof(MediaServerSettings.DefaultScanIntervalMinutes)]       = (5, 10_080),   // and 0 (manual)
        [nameof(MediaServerSettings.MissingFileGraceDays)]             = (1, 365),
        [nameof(MediaServerSettings.MissingFileGuardPercent)]          = (1, 100),
        [nameof(MediaServerSettings.ProbeParallelism)]                 = (1, 16),
        [nameof(MediaServerSettings.HomeMinGenreRowItems)]             = (1, 20),
        [nameof(MediaServerSettings.PinRenewalPlayingWindowMinutes)]   = (1, 120),
        [nameof(MediaServerSettings.AccessTokenLifetimeMinutes)]       = (3, 10_080),
        [nameof(MediaServerSettings.PinRenewedTokenLifetimeMinutes)]   = (3, 1440),
        [nameof(MediaServerSettings.PinRenewalHorizonHours)]           = (1, 168),
        [nameof(MediaServerSettings.TokenRequestBurst)]                = (1, 1000),
        [nameof(MediaServerSettings.TokenRequestRefillSeconds)]        = (1, 3600),
        [nameof(MediaServerSettings.PinLockoutFreeFailures)]           = (0, 20),
        [nameof(MediaServerSettings.PinLockoutInitialSeconds)]         = (1, 3600),
        [nameof(MediaServerSettings.PinLockoutMaxMinutes)]             = (1, 1440),
        [nameof(MediaServerSettings.PlaybackLeaseSeconds)]             = (30, 600),
        [nameof(MediaServerSettings.PlaybackStallTimeoutSeconds)]      = (10, 600),
        [nameof(MediaServerSettings.PlaybackLeadGraceSeconds)]         = (0, 1800),
        [nameof(MediaServerSettings.ClusterNodeSegmentTimeoutSeconds)] = (5, 300),
    };

    /// <summary> Every text setting with a rule, and a value that breaks it. </summary>
    internal static readonly Dictionary<string, string> BadText = new()
    {
        [nameof(MediaServerSettings.ServerName)]         = new string('x', 65),
        [nameof(MediaServerSettings.MetadataPath)]       = "/media/bad\u0001path",
        [nameof(MediaServerSettings.TranscodeCachePath)] = "/media/bad\u0001path",
        [nameof(MediaServerSettings.MetadataLanguage)]   = "english",
        [nameof(MediaServerSettings.RatingCountry)]      = "XX",
    };

    internal enum Kind { Range, Unread }

    /// <summary> Every <c>SNACKS_MEDIA_*</c> setting with each value the server cannot use: below and above its range, not a number, not a switch, a bad text. </summary>
    internal static List<(string Property, string Value, Kind Kind)> Rows()
    {
        var rows = new List<(string, string, Kind)>();
        foreach (var property in typeof(MediaServerSettings).GetProperties().Where(p => p.CanRead && p.CanWrite && p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), true).Length == 0))
        {
            if (property.PropertyType == typeof(int))
            {
                Ranges.Should().ContainKey(property.Name, "every whole-number setting is in the table");
                var (min, max) = Ranges[property.Name];
                var below = property.Name == nameof(MediaServerSettings.DefaultScanIntervalMinutes) ? -1 : min - 1;
                rows.Add((property.Name, below.ToString(System.Globalization.CultureInfo.InvariantCulture), Kind.Range));
                rows.Add((property.Name, (max + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), Kind.Range));
                if (property.Name == nameof(MediaServerSettings.DefaultScanIntervalMinutes)) rows.Add((property.Name, "3", Kind.Range));
                rows.Add((property.Name, "abc", Kind.Unread));
            }
            else if (property.PropertyType == typeof(bool)) rows.Add((property.Name, "maybe", Kind.Unread));
            else if (property.PropertyType == typeof(string))
            {
                BadText.Should().ContainKey(property.Name, "every text setting has a rule in the table");
                rows.Add((property.Name, BadText[property.Name], Kind.Range));
            }
            else throw new InvalidOperationException($"{property.Name}: a setting of a type this table does not cover ({property.PropertyType.Name})");
        }
        return rows;
    }
}
