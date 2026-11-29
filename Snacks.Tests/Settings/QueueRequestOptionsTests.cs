using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Snacks.Controllers;
using Snacks.Models;
using Snacks.Models.Requests;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.Settings;

/// <summary>
///     Which options a manual queue or analyze request (<c>process-file</c>, <c>process-directory</c>,
///     <c>analyze-directory</c>) runs with. <c>options</c> is optional: omitted, <c>null</c>, or <c>{}</c>
///     means the saved settings, read the way <c>GET /api/settings</c> reads them, output location included.
///     Supplied options are used as given. In the EnvConfigOverrides collection because it points
///     SNACKS_WORK_DIR at a scratch folder.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class QueueRequestOptionsTests : IDisposable
{
    private static readonly JsonSerializerOptions RequestOpts = new(JsonSerializerDefaults.Web);

    private readonly string  _root = Directory.CreateTempSubdirectory("snacks-reqopts-").FullName;
    private readonly string? _priorWorkDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR");

    public QueueRequestOptionsTests()
    {
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", Path.Combine(_root, "work"));
        EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string>());
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", _priorWorkDir);
        EnvConfigOverrides.SetEnvironmentForTesting(null);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void WriteSavedSettings(string json)
    {
        var configDir = Path.Combine(_root, "work", "config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "settings.json"), json);
    }

    private const string Saved = """
        {
            "Format": "mp4",
            "Codec": "h265",
            "Encoder": "hevc_nvenc",
            "TargetBitrate": 2500,
            "OutputDirectory": "/media/converted",
            "EncodeDirectory": "/scratch/encode",
            "DeleteOriginalFile": true,
            "PreserveOriginalAudio": true,
            "AudioOutputs": [ { "Codec": "aac", "Layout": "Stereo", "BitrateKbps": 128 } ]
        }
        """;

    /// <summary> Binds the body as MVC does, then resolves it as the controller does. </summary>
    private static EncoderOptions Resolve(string body)
    {
        var request = JsonSerializer.Deserialize<ProcessFileRequest>(body, RequestOpts)!;
        var raw     = RequestEncoderOptions.Member(JsonDocument.Parse(body).RootElement, "options");
        return RequestEncoderOptions.Resolve(request.Options, raw, () => SettingsController.LoadSavedOptions(new FileService()));
    }

    [Theory]
    [InlineData("""{"filePath":"/lib/Movie.mkv"}""")]                    // omitted
    [InlineData("""{"filePath":"/lib/Movie.mkv","options":null}""")]     // explicit null
    [InlineData("""{"filePath":"/lib/Movie.mkv","options":{}}""")]       // empty object: no choices made
    public void Request_without_options_runs_with_the_saved_settings_and_output_location(string body)
    {
        WriteSavedSettings(Saved);

        var options = Resolve(body);

        options.Encoder.Should().Be("hevc_nvenc");
        options.TargetBitrate.Should().Be(2500);
        options.Format.Should().Be("mp4");
        options.OutputDirectory.Should().Be("/media/converted");
        options.EncodeDirectory.Should().Be("/scratch/encode");
        options.DeleteOriginalFile.Should().BeTrue();
        options.AudioOutputs.Should().ContainSingle().Which.Layout.Should().Be("Stereo");
    }

    [Fact]
    public void Request_with_options_runs_with_them_as_given()
    {
        WriteSavedSettings(Saved);

        var options = Resolve("""
            {"filePath":"/lib/Movie.mkv","options":{"codec":"h264","encoder":"libx264","targetBitrate":1800,"format":"mkv"}}
            """);

        options.Encoder.Should().Be("libx264");
        options.TargetBitrate.Should().Be(1800);
        options.Format.Should().Be("mkv");
        // Members the caller left out take their defaults, not the saved values.
        options.OutputDirectory.Should().BeNull();
        options.DeleteOriginalFile.Should().BeFalse();
        options.AudioOutputs.Should().BeEmpty();
    }

    [Fact]
    public void Request_without_options_and_no_saved_file_runs_with_the_defaults()
    {
        var options = Resolve("""{"filePath":"/lib/Movie.mkv"}""");

        options.Encoder.Should().Be(new EncoderOptions().Encoder);
        options.OutputDirectory.Should().BeNull();
    }

    [Fact]
    public void Saved_settings_for_a_request_get_the_legacy_audio_migration_like_the_settings_page()
    {
        WriteSavedSettings("""{"Encoder":"libx265","AudioCodec":"aac","TwoChannelAudio":true,"AudioBitrateKbps":192}""");

        var options = Resolve("""{"filePath":"/lib/Movie.mkv"}""");

        options.PreserveOriginalAudio.Should().BeFalse();
        options.AudioOutputs.Should().ContainSingle().Which.BitrateKbps.Should().Be(192);
    }

    [Theory]
    [InlineData("""{"filePath":"/lib/Movie.mkv"}""")]
    [InlineData("""{"directoryPath":"/lib","recursive":true,"options":null}""")]
    public void Omitted_or_null_options_bind_to_null(string body)
    {
        JsonSerializer.Deserialize<ProcessFileRequest>(body, RequestOpts)!.Options.Should().BeNull();
        JsonSerializer.Deserialize<ProcessDirectoryRequest>(body, RequestOpts)!.Options.Should().BeNull();
    }

    [Fact]
    public async Task Body_reader_keeps_the_raw_options_and_rewinds_the_body_for_the_binder()
    {
        const string body = """{"filePath":"/lib/Movie.mkv","options":{"audioCodec":"aac","audioOutputs":[]}}""";
        var http = new DefaultHttpContext();
        http.Request.ContentType = "application/json";
        http.Request.Body        = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var executing = new ResourceExecutingContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor()),
            new List<IFilterMetadata>(), new List<IValueProviderFactory>());
        bool ranNext = false;

        await new RequestEncoderOptionsAttribute().OnResourceExecutionAsync(executing, () =>
        {
            ranNext = true;
            return Task.FromResult(new ResourceExecutedContext(executing, new List<IFilterMetadata>()));
        });

        ranNext.Should().BeTrue();
        http.Request.Body.Position.Should().Be(0);
        new StreamReader(http.Request.Body).ReadToEnd().Should().Be(body);
        var raw = RequestEncoderOptions.RawOptions(http);
        raw.Should().NotBeNull();
        RequestEncoderOptions.Member(raw!.Value, "audioOutputs")!.Value.GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Body_reader_leaves_a_body_without_options_alone()
    {
        var http = new DefaultHttpContext();
        http.Request.ContentType = "application/json";
        http.Request.Body        = new MemoryStream(Encoding.UTF8.GetBytes("""{"filePath":"/lib/Movie.mkv"}"""));
        var executing = new ResourceExecutingContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor()),
            new List<IFilterMetadata>(), new List<IValueProviderFactory>());

        await new RequestEncoderOptionsAttribute().OnResourceExecutionAsync(executing,
            () => Task.FromResult(new ResourceExecutedContext(executing, new List<IFilterMetadata>())));

        RequestEncoderOptions.RawOptions(http).Should().BeNull();
        http.Request.Body.Position.Should().Be(0);
    }
}
