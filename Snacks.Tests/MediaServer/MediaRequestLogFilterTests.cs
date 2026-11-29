using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using Snacks.MediaServer;
using Xunit;

namespace Snacks.Tests.MediaServer;

/// <summary>
///     The operation log drops the routine ASP.NET Core Information lines of every player API path but
///     sign-in, and of the admin Now playing poll — progress reports, Direct Play range reads, subtitles, trickplay, artwork and
///     browsing wrote about 1.1 KB each, so at a hundred streams the 7 × 10 MB log kept under two hours. Warnings, every line
///     Snacks writes and every transcoder route's lines are kept (checked against every route the transcoder's controllers
///     declare, and through a real Serilog pipeline built like <c>Program.cs</c>'s).
/// </summary>
public sealed class MediaRequestLogFilterTests
{
    private const string Routing = "Microsoft.AspNetCore.Routing.EndpointMiddleware";
    private const string Invoker = "Microsoft.AspNetCore.Mvc.Infrastructure.ControllerActionInvoker";

    private static LogEvent Event(LogEventLevel level, string source, string? path, string text = "Executed endpoint")
    {
        var properties = new List<LogEventProperty> { new("SourceContext", new ScalarValue(source)) };
        if (path != null) properties.Add(new LogEventProperty("RequestPath", new ScalarValue(path)));
        return new LogEvent(DateTimeOffset.UtcNow, level, null, new MessageTemplateParser().Parse(text), properties);
    }

    [Theory]
    // Player API: every route class but auth/* (sessions, progress, file, playlists, segments, subtitles, trickplay, browse, art).
    [InlineData("/api/media/v1/playback/sessions", true)]
    [InlineData("/api/media/v1/playback/sessions/ps_x", true)]
    [InlineData("/api/media/v1/playback/sessions/ps_x/progress", true)]
    [InlineData("/api/media/v1/playback/sessions/ps_x/file", true)]
    [InlineData("/api/media/v1/playback/sessions/ps_x/master.m3u8", true)]
    [InlineData("/api/media/v1/playback/sessions/ps_x/subtitles/e3.vtt", true)]
    [InlineData("/api/media/v1/playback/sessions/ps_x/trickplay.json", true)]
    [InlineData("/api/media/v1/trickplay/0123abcd.jpg", true)]
    [InlineData("/api/media/v1/artwork/0123456789abcdef", true)]
    [InlineData("/api/media/v1/items/42", true)]
    [InlineData("/api/media/v1/home", true)]
    [InlineData("/api/media/v1/me/preferences", true)]
    [InlineData("/api/media/v1/events", true)]
    [InlineData("/API/MEDIA/V1/ITEMS", true)]
    // Sign-in stays logged.
    [InlineData("/api/media/v1/auth/login", false)]
    [InlineData("/api/media/v1/auth/token", false)]
    [InlineData("/api/media/v1/auth/logout", false)]
    [InlineData("/api/media/v1/auth", false)]
    // The admin Now playing poll; an administrator's DELETE of one session and the other admin routes stay.
    [InlineData("/api/media-server/sessions", true)]
    [InlineData("/api/media-server/sessions/", true)]
    [InlineData("/api/media-server/sessions/ps_x", false)]
    [InlineData("/api/media-server/settings", false)]
    [InlineData("/api/media-server/libraries", false)]
    // Cluster media routes.
    [InlineData("/api/cluster/media-source/AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCdE", true)]
    [InlineData("/api/cluster/media-chunks", true)]
    // Transcoder routes.
    [InlineData("/api/queue", false)]
    [InlineData("/api/cluster/heartbeat", false)]
    [InlineData("/api/cluster-admin/status", false)]
    [InlineData("/api/settings", false)]
    [InlineData("/api/media", false)]
    [InlineData("/", false)]
    public void Each_route_class_keeps_or_drops_its_framework_lines(string path, bool dropped)
    {
        MediaRequestLogFilter.IsHotPath(path).Should().Be(dropped);
        MediaRequestLogFilter.IsRoutineHotPathEvent(Event(LogEventLevel.Information, Routing, path)).Should().Be(dropped);
        MediaRequestLogFilter.IsRoutineHotPathEvent(Event(LogEventLevel.Debug, Invoker, path)).Should().Be(dropped);
        MediaRequestLogFilter.IsRoutineHotPathEvent(Event(LogEventLevel.Warning, Invoker, path)).Should().BeFalse("warnings stay");
        MediaRequestLogFilter.IsRoutineHotPathEvent(Event(LogEventLevel.Error, Routing, path)).Should().BeFalse("errors stay");
        MediaRequestLogFilter.IsRoutineHotPathEvent(Event(LogEventLevel.Information, "Snacks.MediaServer.Api.Playback.PlaybackSessionService", path))
                             .Should().BeFalse("Snacks' own lines stay");
    }

    [Fact]
    public void No_route_a_transcoder_controller_declares_loses_a_line()
    {
        // Every attribute route of every controller outside the media-server module, with each {parameter} filled in.
        var routes = TranscoderRoutes().ToList();
        routes.Should().Contain(["/api/queue/stats", "/api/cluster/heartbeat", "/api/cluster-admin/status"], "the scan reads the transcoder's controllers");
        routes.Count.Should().BeGreaterThan(50);
        foreach (var route in routes)
        {
            MediaRequestLogFilter.IsHotPath(route).Should().BeFalse($"{route} is a transcoder route");
            MediaRequestLogFilter.IsRoutineHotPathEvent(Event(LogEventLevel.Information, Routing, route)).Should().BeFalse(route);
        }
    }

    [Fact]
    public void The_operation_log_pipeline_writes_a_transcoder_routes_lines_unchanged_and_drops_only_the_player_routes_routine_ones()
    {
        // The logger as Program.cs builds it (minimum level, the hosting override and the filter), into a capturing sink.
        var sink = new Capture();
        using var logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft.AspNetCore.Hosting.Diagnostics", LogEventLevel.Warning)
            .Filter.ByExcluding(MediaRequestLogFilter.IsRoutineHotPathEvent)
            .WriteTo.Sink(sink)
            .CreateLogger();

        LogEvent[] transcoder =
        [
            Event(LogEventLevel.Information, Routing, "/api/queue", "Executing endpoint"),
            Event(LogEventLevel.Information, Invoker, "/api/queue", "Executed action"),
            Event(LogEventLevel.Information, Routing, "/api/cluster/heartbeat", "Executed endpoint"),
            Event(LogEventLevel.Warning, Invoker, "/api/settings", "Slow action"),
        ];
        LogEvent[] player =
        [
            Event(LogEventLevel.Information, Routing, "/api/media/v1/playback/sessions/ps_x/progress"),
            Event(LogEventLevel.Information, Invoker, "/api/media/v1/playback/sessions/ps_x/file"),
            Event(LogEventLevel.Information, Routing, "/api/media-server/sessions"),
        ];
        var kept = new[]
        {
            Event(LogEventLevel.Information, Routing, "/api/media/v1/auth/login"),
            Event(LogEventLevel.Warning, Invoker, "/api/media/v1/playback/sessions/ps_x/progress", "Slow action"),
            Event(LogEventLevel.Information, "Snacks.MediaServer.Api.Playback.PlaybackSessionService", "/api/media/v1/playback/sessions", "Playback session created"),
        };
        foreach (var e in transcoder.Concat(player).Concat(kept)) logger.Write(e);

        sink.Events.Should().Equal(transcoder.Concat(kept), "a transcoder route's lines reach the log as they are (the same instances, in order)");
    }

    /// <summary> Concrete paths of every attribute route the transcoder's controllers declare (parameters filled with <c>x</c>). </summary>
    private static IEnumerable<string> TranscoderRoutes()
    {
        var controllers = typeof(Snacks.Controllers.ClusterController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract
                        && !(t.Namespace ?? "").StartsWith("Snacks.MediaServer", StringComparison.Ordinal));
        foreach (var controller in controllers)
        {
            var prefixes = controller.GetCustomAttributes<RouteAttribute>(inherit: true).Select(r => r.Template).DefaultIfEmpty("").ToList();
            foreach (var method in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                var templates = method.GetCustomAttributes<HttpMethodAttribute>(inherit: true).Select(a => a.Template)
                                      .Concat(method.GetCustomAttributes<RouteAttribute>(inherit: true).Select(r => r.Template)).ToList();
                if (templates.Count == 0) templates.Add(null);
                foreach (var prefix in prefixes)
                foreach (var template in templates)
                {
                    var combined = template != null && template.StartsWith('/') ? template
                                 : string.Join('/', new[] { prefix, template }.Where(p => !string.IsNullOrEmpty(p)));
                    if (string.IsNullOrEmpty(combined)) continue;
                    yield return "/" + System.Text.RegularExpressions.Regex.Replace(combined.TrimStart('~', '/'), @"\{[^}]*\}", "x");
                }
            }
        }
    }

    private sealed class Capture : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
