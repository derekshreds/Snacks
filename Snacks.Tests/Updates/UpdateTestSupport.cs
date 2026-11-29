using System.Net;
using System.Text;
using Snacks.Models;
using Snacks.Services.Updates;

namespace Snacks.Tests.Updates;

/// <summary> A clock the test moves by hand. </summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

/// <summary> The cluster as the update service sees it, set by the test. </summary>
internal sealed class FakeClusterContext : IUpdateClusterContext
{
    public UpdateRole Role { get; set; } = UpdateRole.Standalone;
    public string NodeName { get; set; } = "Tower";
    public MasterUpdatePolicy? MasterPolicy { get; set; }
    public string? MasterVersionRejection { get; set; }
    public bool Busy { get; set; }
    public bool IsTranscodeActive() => Busy || Encodes > 0;
    /// <summary> Running encodes, for the wind-down's "finishing N encodes". </summary>
    public int Encodes { get; set; }
    public (int Encodes, int Playbacks) ActiveWork() => (Encodes, 0);
    public UpdateHold Hold { get; } = new();
}

/// <summary>
///     Answers every request from a script and records what was sent, for both the release check and cluster calls.
///     <see cref="Respond"/> returns the answer; it may throw to simulate a network failure.
/// </summary>
internal sealed class ScriptedHttp : HttpMessageHandler, IHttpClientFactory
{
    private readonly List<HttpRequestMessage> _requests = new();
    private readonly List<string?> _bodies = new();

    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } =
        _ => new HttpResponseMessage(HttpStatusCode.NotFound);

    public IReadOnlyList<HttpRequestMessage> Requests { get { lock (_requests) return _requests.ToList(); } }

    public IReadOnlyList<string?> Bodies { get { lock (_requests) return _bodies.ToList(); } }

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_requests) { _requests.Add(request); _bodies.Add(body); }
        return Respond(request);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary> A temporary config folder, deleted at the end of the test. </summary>
internal sealed class TempConfigDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("snacks-updates-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary> Versions relative to the running build, so the tests keep passing when the version moves. </summary>
internal static class Versions
{
    public static ReleaseVersion Current => ReleaseVersion.Parse(Snacks.AppVersion.Current)!.Value;

    public static int Major => Current.Major;

    /// <summary> A newer release of this major version. </summary>
    public static string NewerSameMajor => $"{Major}.{Current.Minor + 1}.0";

    /// <summary> The first release of the next major version. </summary>
    public static string NextMajor => $"{Major + 1}.0.0";

    /// <summary> A release of the previous major version. </summary>
    public static string PreviousMajor => $"{Math.Max(Major - 1, 0)}.9.9";
}
