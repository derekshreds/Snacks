using Serilog.Events;

namespace Snacks.MediaServer;

/// <summary>
///     Which routine ASP.NET Core log events of the media server's high-rate routes the
///     operation log leaves out — the cluster's media-source reads and node chunk long-polls and the players' segment, init and
///     playlist requests each wrote about four Information lines ("Route matched", "Executing endpoint", "Executed action",
///     "Executed endpoint"), thousands per second at a hundred streams, which rolled the whole 7 × 10 MB log (auth failures,
///     warnings, cluster history) out within minutes. Only <c>Microsoft.AspNetCore.*</c> events at Information or below whose
///     request path is one of those routes are dropped; every other event — every transcoder route, every warning or error,
///     and every line Snacks itself writes — is kept, so a transcoder-only install (which serves none of these routes) logs
///     exactly what it did.
/// </summary>
/// <remarks>
///     The routes are now every player API path (<c>/api/media/v1/…</c>) except sign-in
///     (<c>/api/media/v1/auth/…</c>), and the admin Now playing poll (<c>GET /api/media-server/sessions</c>, every 2 s per open
///     tab). Progress reports (every 10 s per session), Direct Play range reads, subtitles, trickplay, artwork and browsing each
///     still wrote about 1.1 KB of framework lines, so at a hundred streams the 70 MB log kept under two hours. What the media
///     server itself logs about a session (its creation, method and reason, its end) is a Snacks line and stays.
/// </remarks>
public static class MediaRequestLogFilter
{
    /// <summary> The player API's path prefix. </summary>
    private const string PlayerApi = "/api/media/v1/";

    /// <summary> Sign-in, token refresh and sign-out: their framework lines stay (a history of sign-in attempts). </summary>
    private const string PlayerAuth = "/api/media/v1/auth/";

    /// <summary> The admin Now playing poll (<c>now-playing.js</c>). </summary>
    private const string AdminSessions = "/api/media-server/sessions";

    /// <summary> Whether <paramref name="logEvent"/> is a routine framework line of a media-server hot path (Serilog <c>Filter.ByExcluding</c>). </summary>
    /// <param name="logEvent"> A Serilog event. </param>
    public static bool IsRoutineHotPathEvent(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        if (logEvent.Level > LogEventLevel.Information) return false;
        if (!logEvent.Properties.TryGetValue("SourceContext", out var context) || context is not ScalarValue { Value: string source }
            || !source.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal)) return false;
        return logEvent.Properties.TryGetValue("RequestPath", out var value) && value is ScalarValue { Value: string path } && IsHotPath(path);
    }

    /// <summary>
    ///     The high-rate routes: <c>/api/cluster/media-source/…</c> (node source reads), <c>/api/cluster/media-chunks…</c> (node
    ///     chunk calls), every player API path but <c>/api/media/v1/auth/…</c> (sessions, progress, files, playlists,
    ///     segments, subtitles, trickplay, artwork, browsing, events) and the admin Now playing poll <c>/api/media-server/sessions</c>
    ///     (its <c>DELETE …/sessions/{id}</c>, an administrator stopping a session, stays logged).
    /// </summary>
    /// <param name="path"> A request path. </param>
    public static bool IsHotPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (path.StartsWith("/api/cluster/media-source/", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.StartsWith("/api/cluster/media-chunks", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.StartsWith(PlayerApi, StringComparison.OrdinalIgnoreCase))
            return !path.StartsWith(PlayerAuth, StringComparison.OrdinalIgnoreCase) && !path.Equals(PlayerAuth[..^1], StringComparison.OrdinalIgnoreCase);
        return path.Equals(AdminSessions, StringComparison.OrdinalIgnoreCase) || path.Equals(AdminSessions + "/", StringComparison.OrdinalIgnoreCase);
    }
}
