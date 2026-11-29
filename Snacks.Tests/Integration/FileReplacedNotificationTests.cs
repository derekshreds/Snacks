using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Snacks.Models;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.Integration;

/// <summary>
///     The <c>FileReplaced</c> notification: after an output replaces its original or is written beside
///     it, webhook destinations get one JSON POST describing the file, retried briefly when the receiver
///     is down. In the EnvConfigOverrides collection because it points SNACKS_WORK_DIR at a scratch folder
///     (the service keeps <c>notifications.json</c> there).
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class FileReplacedNotificationTests : IDisposable
{
    private readonly string  _root = Directory.CreateTempSubdirectory("snacks-notify-").FullName;
    private readonly string? _priorWorkDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR");

    public FileReplacedNotificationTests() => Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", _root);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", _priorWorkDir);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    /// <summary> Answers each POST with the next scripted status (the last one repeats) and keeps what it was sent. </summary>
    private sealed class Receiver(params HttpStatusCode[] statuses) : HttpMessageHandler, IHttpClientFactory
    {
        private int _calls;
        public ConcurrentQueue<(string Body, Dictionary<string, string> Headers)> Received { get; } = new();

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body    = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            Received.Enqueue((body, headers));
            int call = Interlocked.Increment(ref _calls) - 1;
            return new HttpResponseMessage(statuses[Math.Min(call, statuses.Length - 1)]);
        }
    }

    private static readonly FileReplacedNotice Notice = new(
        JobId: "job-1",
        SourcePath: "/lib/Show/S01E01.mkv",
        OutputPath: "/lib/Show/S01E01.mp4",
        Action: FileReplacedNotice.Replaced,
        SourceSize: 2_000_000_000,
        OutputSize: 900_000_000,
        SourceDurationSeconds: 2640.5,
        OutputDurationSeconds: 2640.4,
        Codec: "hevc");

    private static NotificationService Service(Receiver receiver, bool fileReplaced = true, string? secret = null)
    {
        var service = new NotificationService(new ConfigFileService(new FileService()), receiver)
        {
            FileEventRetryDelays = [TimeSpan.Zero, TimeSpan.Zero],
        };
        service.SaveConfig(new NotificationConfig
        {
            Destinations = [new NotificationDestination { Url = "http://hooks.example/snacks", Type = "webhook", Secret = secret }],
            Events       = new NotificationEventToggles { FileReplaced = fileReplaced },
        });
        return service;
    }

    [Fact]
    public async Task Webhook_gets_every_file_field_in_one_post()
    {
        var receiver = new Receiver(HttpStatusCode.OK);

        await Service(receiver).NotifyFileReplacedAsync(Notice);

        receiver.Received.Should().ContainSingle();
        using var doc = JsonDocument.Parse(receiver.Received.Single().Body);
        doc.RootElement.GetProperty("event").GetString().Should().Be("FileReplaced");
        var payload = doc.RootElement.GetProperty("payload");
        payload.GetProperty("jobId").GetString().Should().Be("job-1");
        payload.GetProperty("sourcePath").GetString().Should().Be("/lib/Show/S01E01.mkv");
        payload.GetProperty("outputPath").GetString().Should().Be("/lib/Show/S01E01.mp4");
        payload.GetProperty("action").GetString().Should().Be("replaced");
        payload.GetProperty("sourceSize").GetInt64().Should().Be(2_000_000_000);
        payload.GetProperty("outputSize").GetInt64().Should().Be(900_000_000);
        payload.GetProperty("sourceDuration").GetDouble().Should().Be(2640.5);
        payload.GetProperty("outputDuration").GetDouble().Should().Be(2640.4);
        payload.GetProperty("codec").GetString().Should().Be("hevc");
    }

    [Fact]
    public async Task A_receiver_that_is_down_is_tried_twice_more()
    {
        var receiver = new Receiver(HttpStatusCode.ServiceUnavailable, HttpStatusCode.BadGateway, HttpStatusCode.OK);

        await Service(receiver).NotifyFileReplacedAsync(Notice);

        receiver.Received.Should().HaveCount(3);
    }

    [Fact]
    public async Task Retries_stop_after_the_third_attempt()
    {
        var receiver = new Receiver(HttpStatusCode.InternalServerError);

        await Service(receiver).NotifyFileReplacedAsync(Notice);

        receiver.Received.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_receiver_that_refuses_the_request_is_not_retried()
    {
        var receiver = new Receiver(HttpStatusCode.BadRequest);

        await Service(receiver).NotifyFileReplacedAsync(Notice);

        receiver.Received.Should().ContainSingle();
    }

    [Fact]
    public async Task Nothing_is_sent_while_the_event_is_off()
    {
        var receiver = new Receiver(HttpStatusCode.OK);
        var service  = Service(receiver, fileReplaced: false);

        service.WantsFileReplaced().Should().BeFalse();
        await service.NotifyFileReplacedAsync(Notice);

        receiver.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task A_destination_secret_signs_the_post()
    {
        var receiver = new Receiver(HttpStatusCode.OK);

        await Service(receiver, secret: "s3cret").NotifyFileReplacedAsync(Notice);

        var headers = receiver.Received.Single().Headers;
        headers.Should().ContainKey("X-Snacks-Timestamp");
        headers["X-Snacks-Signature"].Should().StartWith("sha256=");
    }

    [Fact]
    public void The_event_is_off_by_default()
        => new NotificationEventToggles().FileReplaced.Should().BeFalse();
}
