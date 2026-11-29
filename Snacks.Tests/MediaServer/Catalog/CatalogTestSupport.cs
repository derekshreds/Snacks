using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Serilog.Core;
using Serilog.Events;
using Snacks.MediaServer;
using Snacks.MediaServer.Catalog;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Providers.Tmdb;
using Snacks.Models;
using Snacks.Services;

namespace Snacks.Tests.MediaServer.Catalog;

/******************************************************************
 *  Test support for the Catalog area.
 *
 *  No test here touches the network: every HttpClient is built over a
 *  recording/fake HttpMessageHandler. Titles and names are synthetic.
 ******************************************************************/

/// <summary> Paths of the shipped fixtures (copied to the test output). </summary>
internal static class CatalogFixtures
{
    public static string Root => Path.Combine(AppContext.BaseDirectory, "MediaServer", "Catalog", "Fixtures");

    public static string DemoDirectory => Path.Combine(Root, "demo");

    public static string Tmdb(string name) => File.ReadAllText(Path.Combine(Root, "tmdb", name));

    /// <summary> Copies the demo fixture folder to a temp folder the test may modify. </summary>
    public static string CopyDemo()
    {
        var target = Directory.CreateTempSubdirectory("snacks-demo-fixtures-").FullName;
        foreach (var file in Directory.EnumerateFiles(DemoDirectory, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(DemoDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        return target;
    }
}

/// <summary> Settable <see cref="ICatalogIntegrations"/>. </summary>
internal sealed class FakeIntegrations : ICatalogIntegrations
{
    public TmdbIntegration Tmdb { get; set; } = new();
    public ArrIntegration Radarr { get; set; } = new();
    public ArrIntegration Sonarr { get; set; } = new();
}

/// <summary> One request a fake handler saw. </summary>
internal sealed record SeenRequest(string Url, string PathAndQuery, string? Authorization, string? ApiKeyHeader);

/// <summary> Records requests and answers them with a delegate. </summary>
internal sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : this((request, _) => Task.FromResult(respond(request))) { }

    public ConcurrentQueue<SeenRequest> Requests { get; } = new();

    public int Count => Requests.Count;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue(new SeenRequest(request.RequestUri!.AbsoluteUri, request.RequestUri.PathAndQuery,
                                         request.Headers.Authorization?.ToString(),
                                         request.Headers.TryGetValues("X-Api-Key", out var keys) ? keys.Single() : null));
        return respond(request, cancellationToken);
    }
}

/// <summary> A handler that fails the test if anything tries to use the network. </summary>
internal sealed class NetworkBlockedHandler : HttpMessageHandler
{
    public int Attempts;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Attempts);
        throw new InvalidOperationException("Network access is blocked in this test.");
    }
}

/// <summary> <see cref="IHttpClientFactory"/> over one handler (not disposed by the clients). </summary>
internal sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

/// <summary> HTTP response helpers. </summary>
internal static class Responses
{
    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Status(HttpStatusCode status) => new(status) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Image(byte[] bytes, string mediaType)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) { Headers = { ContentType = new(mediaType) } } };

    public static string Query(HttpRequestMessage request, string name)
        => System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)[name] ?? "";
}

/// <summary> How a <see cref="FaultyBody"/> misbehaves once its first bytes were read. </summary>
internal enum BodyFault
{
    /// <summary> Never sends another byte and never closes (a stalled proxy or paused container). </summary>
    Stall,

    /// <summary> The connection is reset ("response ended prematurely", an <see cref="HttpIOException"/>). </summary>
    Reset,
}

/// <summary> A response body that delivers some bytes and then stalls or fails (no network involved). </summary>
internal sealed class FaultyBody(byte[] prefix, BodyFault fault) : System.IO.Stream
{
    private int _position;

    /// <summary> A 200 response whose body is the first half of <paramref name="body"/>, then <paramref name="fault"/>. </summary>
    public static HttpResponseMessage Response(byte[] body, string mediaType, BodyFault fault)
        => new(HttpStatusCode.OK)
        {
            Content = new StreamContent(new FaultyBody(body[..(body.Length / 2)], fault)) { Headers = { ContentType = new(mediaType) } },
        };

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _position; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position < prefix.Length)
        {
            var count = Math.Min(buffer.Length, prefix.Length - _position);
            prefix.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
        if (fault == BodyFault.Reset) throw new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.");
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
///     A TMDB provider over a fake handler, with a temp work dir (settings store) and a settable key.
///     Disposing restores <c>SNACKS_WORK_DIR</c>.
/// </summary>
internal sealed class TmdbHarness : IDisposable
{
    public const string V3Key = "0123456789abcdef0123456789abcdef";
    public const string V4Token = "eyJhbGciOiJIUzI1NiJ9.synthetic-read-access-token.signature";

    /// <summary> Stands in for Snacks' built-in token (tests never send the real one). </summary>
    public const string BuiltInToken = "eyJhbGciOiJIUzI1NiJ9.synthetic-built-in-token.signature";

    private readonly TempWorkDir _work = new();

    public TmdbHarness(Func<HttpRequestMessage, HttpResponseMessage> respond, string key = V3Key, string language = "en-US")
        : this(new RecordingHandler(respond), key, language) { }

    public TmdbHarness(RecordingHandler handler, string key = V3Key, string language = "en-US", TimeProvider? clock = null)
    {
        Handler      = handler;
        Integrations = new FakeIntegrations { Tmdb = new TmdbIntegration { Enabled = true, ApiKey = key } };
        Settings     = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
        if (language != "en-US")
        {
            var settings = Settings.Current.Clone();
            settings.MetadataLanguage = language;
            Settings.Save(settings);
        }
        Limiter  = new ProviderRequestLimiter(clock);
        Provider = new TmdbMetadataProvider(new HandlerFactory(handler), Integrations, Limiter, Settings);
    }

    public RecordingHandler Handler { get; }
    public FakeIntegrations Integrations { get; }
    public MediaServerSettingsStore Settings { get; }
    public ProviderRequestLimiter Limiter { get; }
    public TmdbMetadataProvider Provider { get; }

    public void Dispose()
    {
        Provider.Dispose();
        _work.Dispose();
    }
}

/// <summary> Routes TMDB fixture requests by path (and language / year where it matters). </summary>
internal static class TmdbRoutes
{
    public static HttpResponseMessage Standard(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        var language = Responses.Query(request, "language");
        return path switch
        {
            "/3/movie/9001" when Responses.Query(request, "append_to_response").Length == 0 => Responses.Json(CatalogFixtures.Tmdb("movie-9001-base-en.json")),
            "/3/movie/9001" when language == "de-DE" => Responses.Json(CatalogFixtures.Tmdb("movie-9001-de.json")),
            "/3/movie/9001" => Responses.Json(CatalogFixtures.Tmdb("movie-9001.json")),
            "/3/tv/7001" => Responses.Json(CatalogFixtures.Tmdb("show-7001.json")),
            "/3/tv/7001/season/1" when language == "de-DE" => Responses.Json(CatalogFixtures.Tmdb("season-7001-1-de.json")),
            "/3/tv/7001/season/1" => Responses.Json(CatalogFixtures.Tmdb("season-7001-1.json")),
            "/3/tv/7001/season/2" => Responses.Json(CatalogFixtures.Tmdb("season-7001-2.json")),
            "/3/find/tt0009001" => Responses.Json(CatalogFixtures.Tmdb("find-imdb-tt0009001.json")),
            "/3/find/371001" => Responses.Json(CatalogFixtures.Tmdb("find-tvdb-371001.json")),
            "/3/find/9100002" => Responses.Json(CatalogFixtures.Tmdb("find-tvdb-9100002.json")),
            "/3/search/movie" => SearchMovie(request),
            "/3/search/tv" => SearchTv(request),
            _ => Responses.Status(HttpStatusCode.NotFound),
        };
    }

    private static HttpResponseMessage SearchMovie(HttpRequestMessage request)
    {
        var query = Responses.Query(request, "query");
        var year = Responses.Query(request, "primary_release_year");
        return query switch
        {
            "Harbor Lights" when year == "1984" => Responses.Json(CatalogFixtures.Tmdb("search-movie-harbor-lights-1984.json")),
            "Harbor Lights" when year.Length == 0 => Responses.Json(CatalogFixtures.Tmdb("search-movie-harbor-lights.json")),
            "Le Ciel Errant" when year is "" or "1999" => Responses.Json(CatalogFixtures.Tmdb("search-movie-original-title.json")),
            "Twin Harbors" when year.Length == 0 => Responses.Json(CatalogFixtures.Tmdb("search-movie-twins.json")),
            _ => Responses.Json(CatalogFixtures.Tmdb("search-empty.json")),
        };
    }

    private static HttpResponseMessage SearchTv(HttpRequestMessage request)
    {
        var query = Responses.Query(request, "query");
        var year = Responses.Query(request, "first_air_date_year");
        return query switch
        {
            "Northwind Station" when year == "2011" => Responses.Json(CatalogFixtures.Tmdb("search-tv-northwind-2011.json")),
            "Northwind Station" when year.Length == 0 => Responses.Json(CatalogFixtures.Tmdb("search-tv-northwind.json")),
            _ => Responses.Json(CatalogFixtures.Tmdb("search-empty.json")),
        };
    }
}

/// <summary>
///     Captures Microsoft.Extensions.Logging output (incl. HttpClientFactory's handlers). Each event is
///     also kept with its category and level (<see cref="Entries"/>), so a test can assert that nothing — EF Core's and Kestrel's own
///     categories included — logged at Warning or above.
/// </summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    /// <summary> Every logged event (not scopes), with its category and level; the text is the formatted message and the exception. </summary>
    public ConcurrentQueue<(string Category, LogLevel Level, string Text)> Entries { get; } = new();

    /// <summary> Every event at <paramref name="level"/> or above, as "category level: text". </summary>
    public List<string> AtOrAbove(LogLevel level) => Entries.Where(e => e.Level >= level && e.Level != LogLevel.None)
        .Select(e => $"{e.Category} {e.Level}: {e.Text}").ToList();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose() { }

    private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            owner.Lines.Enqueue($"{category} scope: {state}");
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            owner.Entries.Enqueue((category, logLevel, $"{formatter(state, exception)} {exception}"));
            owner.Lines.Enqueue($"{category} {logLevel}: {formatter(state, exception)} {state} {exception}");
        }
    }
}

/// <summary>
///     Runs ALONE, after every parallel collection. Every class that asserts
///     on the global Serilog sink (<see cref="CapturingSerilogSink"/> or another capture installed as <c>Log.Logger</c>) belongs here: the
///     logger is process-global, so a class of another collection running at the same time would log into the sink (the module logs through
///     the static <c>Log</c>) or replace it. xunit 2.x runs the DisableParallelization collections one at a time after the parallel ones, so
///     these classes stay serial with <c>EnvConfigOverrides</c> as well (they set SNACKS_WORK_DIR and other variables).
/// </summary>
[Xunit.CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GlobalLogSinkCollection
{
    /// <summary> The collection's name. </summary>
    public const string Name = "Global log sink";
}

/// <summary>
///     Captures Serilog events (the module logs through the static <c>Log</c>) while installed as <c>Log.Logger</c>. A class that uses it
///     joins <see cref="GlobalLogSinkCollection"/>.
///     Each event is kept WITH its level (<see cref="Events"/>), so a test can pin the level a line is
///     logged at; <see cref="Lines"/> keeps the level-agnostic text (message + exception) for the tests that need no level.
/// </summary>
internal sealed class CapturingSerilogSink : ILogEventSink
{
    /// <summary> Every event's text: the rendered message, a space, the exception (if any). Level-agnostic. </summary>
    public ConcurrentQueue<string> Lines { get; } = new();

    /// <summary> Every event, in arrival order, with its level and its SourceContext (null when it has none). </summary>
    public ConcurrentQueue<(LogEventLevel Level, string Text, string? Source)> Events { get; } = new();

    public void Emit(LogEvent logEvent)
    {
        var text = logEvent.RenderMessage() + " " + logEvent.Exception;
        Events.Enqueue((logEvent.Level, text, SourceOf(logEvent)));
        Lines.Enqueue(text);
    }

    /// <summary> The event's SourceContext property (the logger's category), or null. </summary>
    internal static string? SourceOf(LogEvent logEvent)
        => logEvent.Properties.TryGetValue("SourceContext", out var value) ? (value as ScalarValue)?.Value?.ToString() ?? value.ToString() : null;

    /// <summary>
    ///     One captured event as an assertion prints it — level, SourceContext, the first 300
    ///     characters of its text — with every <paramref name="redact"/> string replaced (a secret a test planted is never printed).
    /// </summary>
    public static string Show((LogEventLevel Level, string Text, string? Source) e, params string[] redact)
    {
        var text = e.Text;
        foreach (var secret in redact)
            if (!string.IsNullOrEmpty(secret)) text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
        return $"{e.Level} [{e.Source ?? "(none)"}] {(text.Length > 300 ? text[..300] + "…" : text)}";
    }

    /// <summary> <see cref="Show"/> without redaction (a method group for <c>Select</c>). </summary>
    public static string Show((LogEventLevel Level, string Text, string? Source) e) => Show(e, []);

    /// <summary> The text of every event logged at exactly <paramref name="level"/>. </summary>
    public List<string> At(LogEventLevel level) => Events.Where(e => e.Level == level).Select(e => e.Text).ToList();

    /// <summary> The text of every event logged at <paramref name="level"/> or above (e.g. Warning: Warning, Error, Fatal). </summary>
    public List<string> AtOrAbove(LogEventLevel level) => Events.Where(e => e.Level >= level).Select(e => e.Text).ToList();

    /// <summary> Installs a capturing global logger; disposing restores the previous one. </summary>
    public static IDisposable Install(out CapturingSerilogSink sink)
    {
        var previous = Serilog.Log.Logger;
        var capture = new CapturingSerilogSink();
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(capture).CreateLogger();
        sink = capture;
        return new Restore(previous);
    }

    private sealed class Restore(Serilog.ILogger previous) : IDisposable
    {
        public void Dispose() => Serilog.Log.Logger = previous;
    }
}
