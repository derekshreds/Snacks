using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Snacks.Controllers;
using Snacks.Hubs;
using Snacks.Models;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     The numbers and stamps that cross a cluster are culture-invariant at both ends —
///     the master writes <c>X-Duration</c> (<see cref="ClusterFileTransferService.DurationHeaderValue"/>) and the node reads it
///     (<see cref="ClusterController.ReceiveFile"/>) under any pair of process cultures; the master's <c>localTimeIso</c> (read by the
///     dashboard's <c>Date.parse</c>) is Gregorian with <c>-</c> and <c>:</c> under any culture. Decimal-comma (de-DE, fi-FI), a
///     non-<c>:</c> time separator (fi-FI), the Thai Buddhist calendar (th-TH) and the Umm al-Qura calendar (ar-SA).
/// </summary>
public sealed class ClusterWireCultureTests
{
    public static readonly string[] Cultures = ["fi-FI", "th-TH", "de-DE", "ar-SA", "en-US", ""];

    public static IEnumerable<object[]> Pairs() => from sender in Cultures from receiver in Cultures select new object[] { sender, receiver };

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
        private readonly CultureInfo _ui = CultureInfo.CurrentUICulture;

        public CultureScope(string name)
        {
            var culture = name.Length == 0 ? CultureInfo.InvariantCulture : new CultureInfo(name);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }

        public void Dispose()
        {
            CultureInfo.CurrentCulture = _culture;
            CultureInfo.CurrentUICulture = _ui;
        }
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task X_duration_written_by_a_master_under_any_culture_is_read_as_the_same_seconds_by_a_node_under_any_culture(string sender, string receiver)
    {
        const double length = 5953.234567;
        string header;
        using (new CultureScope(sender)) header = ClusterFileTransferService.DurationHeaderValue(length);
        header.Should().Be("5953.234567", $"one wire format whatever the master's culture ({sender})");
        double? read;
        using (new CultureScope(receiver)) read = await NodeReadsAsync(header);
        read.Should().Be(length, $"the node ({receiver}) reads what the master ({sender}) wrote");
    }

    [Theory]
    [InlineData("fi-FI")]
    [InlineData("th-TH")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    public void The_masters_local_time_is_gregorian_with_dashes_and_colons_under_any_culture(string culture)
    {
        // GetMasterTime reads no field: the controller needs none of its services for it.
        var controller = (ClusterAdminController)RuntimeHelpers.GetUninitializedObject(typeof(ClusterAdminController));
        string iso;
        using (new CultureScope(culture))
        {
            var value = ((JsonResult)controller.GetMasterTime()).Value!;
            iso = (string)value.GetType().GetProperty("localTimeIso")!.GetValue(value)!;
        }
        iso.Should().MatchRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}$", $"{culture}: Date.parse's ISO local form");
        var parsed = DateTime.ParseExact(iso, "yyyy'-'MM'-'dd'T'HH':'mm':'ss", CultureInfo.InvariantCulture);
        (parsed - DateTime.Now).Duration().Should().BeLessThan(TimeSpan.FromMinutes(1), $"{culture}: the Gregorian local time, not another calendar's year");
    }

    [Theory]
    [InlineData("fi-FI")]
    [InlineData("th-TH")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    public async Task Both_upload_send_sites_write_x_duration_in_the_wire_format_under_any_culture(string culture)
    {
        // The master sends X-Duration at two sites — every chunk of an upload
        // (a resumed one too: the same loop) and the completion signal of a node that already has the file. The theory above tests the helper and
        // the node; this one the master's real send sites, through UploadFileToNodeAsync, under the process culture.
        var temp = Directory.CreateTempSubdirectory("snacks-wire-send-").FullName;
        try
        {
            var path = System.IO.Path.Combine(temp, "clip.mkv");
            File.WriteAllBytes(path, new byte[10]);
            foreach (var complete in new[] { false, true })
            {
                var item = new WorkItem { Id = "job-send-" + complete, FileName = "clip.mkv", Path = path, Size = 10, Length = 5953.234567, Bitrate = 5_000_000, AssignedNodeName = "node" };
                var recorder = new UploadRecorder(complete ? 10 : 0);
                using var client = new HttpClient(recorder);
                using (new CultureScope(culture))
                    await new ClusterFileTransferService(new CapturingHub(), null!).UploadFileToNodeAsync(client, "http://node.test", item);
                recorder.Durations.Should().NotBeEmpty(complete ? "the completion signal" : "the chunk");
                recorder.Durations.Should().OnlyContain(d => d == "5953.234567", $"{culture}: one wire format at every send site ({(complete ? "completion" : "chunk")})");
            }
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary> A node for <see cref="ClusterFileTransferService.UploadFileToNodeAsync"/>: takes every PUT, records its <c>X-Duration</c>, counts the bytes. </summary>
    private sealed class UploadRecorder(long received) : HttpMessageHandler
    {
        private long _received = received;

        public List<string> Durations { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put)
            {
                if (request.Headers.TryGetValues("X-Duration", out var values)) lock (Durations) Durations.AddRange(values);
                var body = request.Content == null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
                Interlocked.Add(ref _received, body.Length);
            }
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            response.Headers.Add("X-Received-Bytes", Interlocked.Read(ref _received).ToString(CultureInfo.InvariantCulture));
            return response;
        }
    }

    /// <summary>
    ///     A node's <c>PUT /api/cluster/files/{jobId}</c> of a first 4-byte chunk of a 1000-byte file carrying <paramref name="duration"/> in
    ///     <c>X-Duration</c>: the <c>length</c> its upload progress broadcast (<c>WorkItemUpdated</c>) carries.
    /// </summary>
    private static async Task<double?> NodeReadsAsync(string duration)
    {
        var temp = Directory.CreateTempSubdirectory("snacks-wire-culture-").FullName;
        try
        {
            using var shell = new ClusterServiceShell(new ClusterConfig { Enabled = true, Role = "node", NodeTempDirectory = temp });
            shell.Set("_nodeJobs", NodeJobs(temp));
            var hub = new CapturingHub();
            var controller = new ClusterController(shell.Service, null!, hub, null!, new FileService(), null!);
            var context = new DefaultHttpContext();
            context.Request.Method = "PUT";
            context.Request.Body = new MemoryStream([1, 2, 3, 4]);
            context.Request.Headers["X-Original-FileName"] = "clip.mkv";
            context.Request.Headers["X-Total-Size"] = "1000";
            context.Request.Headers["X-Bitrate"] = "5000000";
            context.Request.Headers["X-Duration"] = duration;
            controller.ControllerContext = new ControllerContext { HttpContext = context };
            await controller.ReceiveFile("job-culture-1");
            var update = hub.Sent.Should().ContainSingle(s => s.Method == "WorkItemUpdated").Subject.Args[0]!;
            return (double?)update.GetType().GetProperty("length")!.GetValue(update);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary> The node's job service with only what a receive reads: its per-job collections and its configuration. </summary>
    private static ClusterNodeJobService NodeJobs(string temp)
    {
        var jobs = (ClusterNodeJobService)RuntimeHelpers.GetUninitializedObject(typeof(ClusterNodeJobService));
        foreach (var field in typeof(ClusterNodeJobService).GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
        {
            if (field.GetValue(jobs) != null) continue;
            var type = field.FieldType;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ConcurrentDictionary<,>)) field.SetValue(jobs, Activator.CreateInstance(type));
            else if (type == typeof(SemaphoreSlim)) field.SetValue(jobs, new SemaphoreSlim(1, 1));
        }
        jobs.Config = new ClusterConfig { Enabled = true, Role = "node", NodeTempDirectory = temp };
        return jobs;
    }

    private sealed class CapturingHub : IHubContext<TranscodingHub>
    {
        private readonly Proxy _proxy = new();

        public ConcurrentQueue<(string Method, object?[] Args)> Sent => _proxy.Sent;

        public IHubClients Clients => _proxy;

        public IGroupManager Groups => throw new NotSupportedException();

        private sealed class Proxy : IHubClients, IClientProxy
        {
            public ConcurrentQueue<(string Method, object?[] Args)> Sent { get; } = new();

            public IClientProxy All => this;

            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;

            public IClientProxy Client(string connectionId) => this;

            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => this;

            public IClientProxy Group(string groupName) => this;

            public IClientProxy Groups(IReadOnlyList<string> groupNames) => this;

            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;

            public IClientProxy User(string userId) => this;

            public IClientProxy Users(IReadOnlyList<string> userIds) => this;

            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                Sent.Enqueue((method, args));
                return Task.CompletedTask;
            }
        }
    }
}
