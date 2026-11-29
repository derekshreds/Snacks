using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Serilog.Events;
using Serilog.Parsing;
using Snacks.Controllers;
using Snacks.MediaServer;
using Snacks.Models;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     <c>GET /api/cluster-admin/config</c> of a transcoder that never turned on
///     playback chunks lists HEAD's members in HEAD's order — the three playback members appear only when set — and the
///     operation log's hot-path filter drops only the media server's routine framework lines. The body also
///     carries <c>useHttps</c> and <c>staleReceiveTimeoutSeconds</c>, so the settings form, which posts it back, never
///     resets them; every setting but the secret survives that round trip.
/// </summary>
public sealed class ClusterConfigViewTests
{
    /// <summary> The response options the app configures (Program.cs). </summary>
    private static readonly JsonSerializerOptions Mvc = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, WriteIndented = true,
        Converters = { new Snacks.Json.UtcDateTimeConverter(), new Snacks.Json.NullableUtcDateTimeConverter() },
    };

    /// <summary> HEAD's <c>GetConfig</c> body, member for member (git show HEAD:Snacks/Controllers/ClusterAdminController.cs). </summary>
    private static object HeadView(ClusterConfig config) => new
    {
        config.Enabled,
        config.Role,
        config.NodeName,
        hasSecret = !string.IsNullOrEmpty(config.SharedSecret),
        config.AutoDiscovery,
        config.LocalEncodingEnabled,
        config.MasterUrl,
        config.NodeTempDirectory,
        config.ManualNodes,
        config.HeartbeatIntervalSeconds,
        config.NodeTimeoutSeconds,
        config.NodeId,
        config.SharedStorageEnabled,
        config.SharedStorageInputPaths,
        config.SharedStorageOutputPaths,
        config.SharedStoragePathRewriteFrom,
        config.SharedStoragePathRewriteTo,
        config.SharedStoragePathRewrites,
    };

    [Fact]
    public void A_config_without_playback_settings_lists_heads_members_in_order_then_useHttps_and_the_stale_receive_timeout()
    {
        foreach (var config in new[]
                 {
                     new ClusterConfig { Enabled = true, Role = "node", NodeName = "node-host", NodeId = "node-1", SharedSecret = "synthetic-secret",
                                         MasterUrl = "http://192.0.2.1:6767", UseHttps = true, StaleReceiveTimeoutSeconds = 20 },
                     new ClusterConfig(),
                 })
        {
            var json = JsonNode.Parse(JsonSerializer.Serialize(ClusterAdminController.ConfigView(config, Mvc), Mvc))!.AsObject();
            var head = JsonNode.Parse(JsonSerializer.Serialize(HeadView(config), Mvc))!.AsObject();
            json.Select(p => p.Key).Should().Equal(head.Select(p => p.Key).Concat(["useHttps", "staleReceiveTimeoutSeconds"]),
                                                   "HEAD's 18 members first, in HEAD's order, then the two that used to be dropped");
            foreach (var (key, value) in head)
                JsonNode.DeepEquals(json[key], value).Should().BeTrue($"{key} keeps HEAD's value");
            json["useHttps"]!.GetValue<bool>().Should().Be(config.UseHttps);
            json["staleReceiveTimeoutSeconds"]!.GetValue<int>().Should().Be(config.StaleReceiveTimeoutSeconds);
            json.ContainsKey("sharedSecret").Should().BeFalse("the secret is never served; hasSecret reports it");
        }
    }

    [Fact]
    public void Every_setting_but_the_secret_survives_the_settings_forms_get_then_post_round_trip()
    {
        // Every public read/write setting gets a value unlike its default, so a member the view leaves out comes back as
        // the default and fails the comparison below.
        var defaults = new ClusterConfig();
        var config = new ClusterConfig();
        var settings = typeof(ClusterConfig).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                                            .Where(p => p.CanRead && p.CanWrite && p.GetSetMethod() != null)
                                            .ToList();
        foreach (var property in settings)
            property.SetValue(config, NonDefault(property.PropertyType, property.Name, property.GetValue(defaults)));

        var posted = JsonSerializer.Deserialize<ClusterConfig>(JsonSerializer.Serialize(ClusterAdminController.ConfigView(config, Mvc), Mvc), Mvc)!;

        settings.Select(p => p.Name).Should().Contain(["UseHttps", "StaleReceiveTimeoutSeconds", "NodeId", "SharedSecret"]);
        foreach (var property in settings.Where(p => p.Name != nameof(ClusterConfig.SharedSecret)))
            JsonSerializer.Serialize(property.GetValue(posted), Mvc).Should().Be(JsonSerializer.Serialize(property.GetValue(config), Mvc),
                                                                                $"{property.Name} must come back from the form unchanged");
        posted.SharedSecret.Should().BeEmpty("the secret is never served — a save without one keeps the stored secret");
    }

    /// <summary> A value of <paramref name="type"/> that differs from <paramref name="current"/> (the default). </summary>
    private static object NonDefault(Type type, string name, object? current)
    {
        if (type == typeof(bool)) return !(bool)current!;
        if (type == typeof(int)) return (int)current! + 7;
        if (type == typeof(string))
            return name == nameof(ClusterConfig.PlaybackEncoder) ? ClusterConfig.PlaybackEncoderSoftware : $"synthetic-{name}";
        if (type == typeof(List<string>)) return new List<string> { $"/synthetic/{name}" };
        if (type == typeof(List<ManualNodeEntry>)) return new List<ManualNodeEntry> { new() { Name = "synthetic-node", Url = "http://192.0.2.7:6767" } };
        if (type == typeof(List<SharedStorageRewrite>)) return new List<SharedStorageRewrite> { new() { From = "/mnt/a", To = "/data/a" } };
        if (type == typeof(Dictionary<string, PlaybackDeviceSetting>))
            return new Dictionary<string, PlaybackDeviceSetting> { ["cpu"] = new() { MaxConcurrency = 2, MaxSessions = 4 } };
        throw new InvalidOperationException($"ClusterConfig.{name} ({type.Name}) needs a non-default test value: add it here");
    }

    [Fact]
    public void Playback_settings_are_appended_only_when_set_so_the_form_round_trips_them()
    {
        var config = new ClusterConfig { Enabled = true, Role = "node", AcceptPlaybackChunks = true };
        var json = JsonNode.Parse(JsonSerializer.Serialize(ClusterAdminController.ConfigView(config, Mvc), Mvc))!.AsObject();
        json["acceptPlaybackChunks"]!.GetValue<bool>().Should().BeTrue();
        json.ContainsKey("playbackDevices").Should().BeFalse();
        json.ContainsKey("playbackEncoder").Should().BeFalse();
        json.Select(p => p.Key).Take(18).Should().Equal(JsonNode.Parse(JsonSerializer.Serialize(HeadView(config), Mvc))!.AsObject().Select(p => p.Key),
                                                        "HEAD's members first, in HEAD's order");

        config.PlaybackEncoder = ClusterConfig.PlaybackEncoderSoftware;
        config.PlaybackDevices = new Dictionary<string, PlaybackDeviceSetting> { ["cpu"] = new() { MaxConcurrency = 2 } };
        json = JsonNode.Parse(JsonSerializer.Serialize(ClusterAdminController.ConfigView(config, Mvc), Mvc))!.AsObject();
        json["playbackEncoder"]!.GetValue<string>().Should().Be("software");
        json["playbackDevices"]!["cpu"]!["maxConcurrency"]!.GetValue<int>().Should().Be(2);
        var back = JsonSerializer.Deserialize<ClusterConfig>(json.ToJsonString(), Mvc)!;
        back.AcceptPlaybackChunks.Should().BeTrue();
        back.PlaybackEncoder.Should().Be("software");
        back.PlaybackDevices!["cpu"].MaxConcurrency.Should().Be(2);
    }

    private static LogEvent Event(LogEventLevel level, string source, string? path)
    {
        var properties = new List<LogEventProperty> { new("SourceContext", new ScalarValue(source)) };
        if (path != null) properties.Add(new LogEventProperty("RequestPath", new ScalarValue(path)));
        return new LogEvent(DateTimeOffset.UtcNow, level, null, new MessageTemplate("x", []), properties);
    }

    [Theory]
    [InlineData("/api/cluster/media-source/AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCdE", true)]
    [InlineData("/api/cluster/media-chunks/mc_abcdefghijklmnopqrstuv/segments/4", true)]
    [InlineData("/api/cluster/media-chunks", true)]
    [InlineData("/api/media/v1/playback/sessions/ps_x/video/v1/abc/12.m4s", true)]
    [InlineData("/api/media/v1/playback/sessions/ps_x/audio/0/abc/index.m3u8", true)]
    [InlineData("/api/media/v1/playback/sessions/ps_x/progress", true)]          // every player API path but auth/*
    [InlineData("/api/media/v1/auth/login", false)]
    [InlineData("/api/cluster/heartbeat", false)]
    [InlineData("/api/cluster/jobs/abc/upload", false)]
    [InlineData("/api/cluster-admin/status", false)]
    [InlineData("/api/queue", false)]
    public void Only_routine_framework_lines_of_the_media_servers_hot_paths_are_dropped(string path, bool hot)
    {
        MediaRequestLogFilter.IsHotPath(path).Should().Be(hot);
        MediaRequestLogFilter.IsRoutineHotPathEvent(Event(LogEventLevel.Information, "Microsoft.AspNetCore.Mvc.Infrastructure.ControllerActionInvoker", path)).Should().Be(hot);
        MediaRequestLogFilter.IsRoutineHotPathEvent(Event(LogEventLevel.Information, "Microsoft.AspNetCore.Routing.EndpointMiddleware", path)).Should().Be(hot);
        MediaRequestLogFilter.IsRoutineHotPathEvent(Event(LogEventLevel.Warning, "Microsoft.AspNetCore.Mvc.Infrastructure.ControllerActionInvoker", path)).Should().BeFalse("warnings stay");
        MediaRequestLogFilter.IsRoutineHotPathEvent(Event(LogEventLevel.Information, "Snacks.MediaServer.Realtime.ClusterMediaSourceController", path)).Should().BeFalse("Snacks' own lines stay");
        MediaRequestLogFilter.IsRoutineHotPathEvent(Event(LogEventLevel.Information, "Microsoft.AspNetCore.Routing.EndpointMiddleware", null)).Should().BeFalse("no request path: kept");
    }
}
