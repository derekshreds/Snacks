using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Admin;

/// <summary>
///     Playback history for the control panel's "History" page (<c>GET /api/media-server/history</c>): every profile's
///     plays, newest first, paged, with the filters an administrator needs (profile, device, title, a time range). Rows are
///     what <see cref="Playback.Sessions.PlaybackSessionManager"/> writes when a video session ends and what
///     <c>POST /items/{id}/played</c> writes for music: the title as it was then, the device, how it played (Direct Play,
///     Direct Stream, transcode), the cluster node that made most of its transcoded video and the stretch watched. Read-only;
///     a player's own history (<c>GET /api/media/v1/me/history</c>) stays policy-filtered and is unchanged. Answers
///     <c>404 server_disabled</c> while the media server is off.
///     <para>
///         Like parental controls ("parental controls require admin auth"), it is a lasting log
///         of every profile's viewing, kids included, so it answers <c>400 admin_auth_required</c> while control-panel sign-in is
///         off — the local network could read it otherwise. Now playing stays readable there (with its notice).
///     </para>
/// </summary>
// Listed in /openapi/v1.json explicitly: without [ApiController] (see MediaServerAdminAttribute) ApiExplorer would skip it.
[MediaServerAdmin]
[Route("api/media-server/history")]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class MediaHistoryController : ControllerBase
{
    /// <summary> Default page size. </summary>
    public const int DefaultTake = 50;

    /// <summary> Largest page. </summary>
    public const int MaxTake = 200;

    /// <summary> Devices the filter list carries at most (most recently seen first). </summary>
    public const int MaxDevices = 500;

    /// <summary> Message of the <c>admin_auth_required</c> answer. </summary>
    public const string SignInRequiredMessage =
        "Playback history needs control-panel sign-in. Turn on authentication under Settings > System > Security first; otherwise anyone " +
        "on your network could read every profile's viewing.";

    private readonly IDbContextFactory<MediaServerDbContext> _contexts;
    private readonly ParentalControlsGuard _guard;

    /// <summary> Creates the controller. </summary>
    /// <param name="contexts"> mediaserver.db. </param>
    /// <param name="guard"> Whether control-panel sign-in is on. </param>
    public MediaHistoryController(IDbContextFactory<MediaServerDbContext> contexts, ParentalControlsGuard guard)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(guard);
        _contexts = contexts;
        _guard    = guard;
    }

    /// <summary>
    ///     <c>{items:[HistoryRow], total, skip, take, profiles:[{id, name}], devices:[{id, name, platform, userId, revoked}]}</c>,
    ///     newest first. Query: <c>userId</c>, <c>deviceId</c>, <c>itemId</c> (integers), <c>from</c> (inclusive) and <c>to</c>
    ///     (exclusive) as ISO 8601 instants, <c>skip</c> (≥ 0) and <c>take</c> (1–200, default 50). Anything else invalid →
    ///     <c>400 bad_request</c> naming every problem. <c>profiles</c> and <c>devices</c> feed the page's filters. While control-panel
    ///     sign-in is off: <c>400 admin_auth_required</c>.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> List()
    {
        if (!_guard.AdminAuthEnabled) return MediaApiError.Result(StatusCodes.Status400BadRequest, MediaApiErrorCodes.AdminAuthRequired, SignInRequiredMessage);
        var problems = new List<string>();
        var userId   = Integer("userId", problems);
        var deviceId = Integer("deviceId", problems);
        var itemId   = Integer("itemId", problems);
        var from     = Instant("from", problems);
        var to       = Instant("to", problems);
        var skip     = Integer("skip", problems) ?? 0;
        var take     = Integer("take", problems) ?? DefaultTake;
        if (skip < 0) problems.Add("skip must be 0 or more.");
        if (take is < 1 or > MaxTake) problems.Add($"take must be from 1 to {MaxTake}.");
        if (from != null && to != null && to <= from) problems.Add("to must be later than from.");
        if (problems.Count > 0) return MediaApiError.BadRequest(string.Join(" ", problems));

        var cancellationToken = HttpContext.RequestAborted;
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken);
        var filter = new HistoryFilter(userId, deviceId, itemId, from, to);
        var (items, total) = await PageAsync(db, filter, skip, take, cancellationToken);
        var profiles = await db.PlayerUsers.AsNoTracking().OrderBy(u => u.DisplayName).ThenBy(u => u.Username)
                               .Select(u => new { u.Id, u.DisplayName, u.Username }).ToListAsync(cancellationToken);
        var devices = await db.PlayerDevices.AsNoTracking().OrderByDescending(d => d.LastSeenAt).ThenBy(d => d.Id).Take(MaxDevices)
                              .Select(d => new { d.Id, d.Name, d.Platform, d.PlayerUserId, d.RevokedAt }).ToListAsync(cancellationToken);
        return Ok(new
        {
            items,
            total,
            skip,
            take,
            profiles = profiles.Select(p => new { p.Id, name = NameOf(p.DisplayName, p.Username) }),
            devices  = devices.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                              .Select(d => new { d.Id, d.Name, d.Platform, userId = d.PlayerUserId, revoked = d.RevokedAt != null }),
        });
    }

    /******************************************************************
     *  Query
     ******************************************************************/

    /// <summary> The filters of one history read (all optional; <see cref="From"/> inclusive, <see cref="To"/> exclusive, UTC). </summary>
    /// <param name="UserId"> One profile. </param>
    /// <param name="DeviceId"> One device. </param>
    /// <param name="ItemId"> One title (movie, episode or track). </param>
    /// <param name="From"> Plays that started at or after this instant. </param>
    /// <param name="To"> Plays that started before this instant. </param>
    public sealed record HistoryFilter(int? UserId, int? DeviceId, int? ItemId, DateTimeOffset? From, DateTimeOffset? To);

    /// <summary> One play for the History page. </summary>
    /// <param name="Id"> <c>PlaybackHistory.Id</c>. </param>
    /// <param name="UserId"> The profile. </param>
    /// <param name="ProfileName"> Its display name (else username); null when the profile is gone. </param>
    /// <param name="DeviceId"> The device; null when it was deleted. </param>
    /// <param name="DeviceName"> Its name. </param>
    /// <param name="Platform"> Its platform. </param>
    /// <param name="ItemId"> The title. </param>
    /// <param name="ItemType"> <c>movie</c>, <c>episode</c>, <c>track</c> …. </param>
    /// <param name="Title"> The title as it was when it played (it survives renames and merges). </param>
    /// <param name="ShowTitle"> An episode's show (a track's artist), as the catalog has it now. </param>
    /// <param name="SeasonNumber"> An episode's season. </param>
    /// <param name="EpisodeNumber"> An episode's number. </param>
    /// <param name="VersionId"> The version played; null when that file was purged. </param>
    /// <param name="StartedAt"> UTC start. </param>
    /// <param name="EndedAt"> UTC end; null while it plays. </param>
    /// <param name="StartPositionSeconds"> Where it started (stored position). </param>
    /// <param name="EndPositionSeconds"> Where it stopped. </param>
    /// <param name="WatchedSeconds"> <c>end − start</c> position, never below 0 (seeking makes it an estimate). </param>
    /// <param name="ElapsedSeconds"> Wall time from start to end (pauses included); null while it plays. </param>
    /// <param name="DurationSeconds"> The title's duration now, when known. </param>
    /// <param name="Completed"> Whether it reached the end (counted as watched). </param>
    /// <param name="Method"> <c>directPlay</c>, <c>directStream</c> or <c>transcode</c> (music: <c>directPlay</c>). </param>
    /// <param name="VideoNode">
    ///     The producer that made most of its transcoded video once a cluster node took part (<c>local</c> = this server, else a
    ///     node's host name); null when this server made all of it, or for Direct Play and Direct Stream.
    /// </param>
    public sealed record HistoryRow(int Id, int UserId, string? ProfileName, int? DeviceId, string? DeviceName, string? Platform, int ItemId, string ItemType,
                                    string Title, string? ShowTitle, int? SeasonNumber, int? EpisodeNumber, int? VersionId, DateTime StartedAt, DateTime? EndedAt,
                                    double StartPositionSeconds, double? EndPositionSeconds, double WatchedSeconds, double? ElapsedSeconds, double? DurationSeconds,
                                    bool Completed, string Method, string? VideoNode);

    /// <summary>
    ///     A page of history (newest first, then by id) and the number of rows the filter matches: three statements — a count, the
    ///     page's ids (the history table alone), and those rows joined to their profile, device and title (left joins: a deleted
    ///     device or a purged file keeps the row).
    /// </summary>
    /// <param name="db"> The context. </param>
    /// <param name="filter"> Filters. </param>
    /// <param name="skip"> Offset. </param>
    /// <param name="take"> Page size. </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<(IReadOnlyList<HistoryRow> Items, int Total)> PageAsync(MediaServerDbContext db, HistoryFilter filter, int skip, int take,
                                                                                  CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(filter);
        var rows = db.PlaybackHistory.AsNoTracking();
        if (filter.UserId is { } user) rows = rows.Where(h => h.PlayerUserId == user);
        if (filter.DeviceId is { } device) rows = rows.Where(h => h.DeviceId == device);
        if (filter.ItemId is { } item) rows = rows.Where(h => h.CatalogItemId == item);
        if (filter.From is { } from)
        {
            var start = from.UtcDateTime;
            rows = rows.Where(h => h.StartedAt >= start);
        }
        if (filter.To is { } to)
        {
            var end = to.UtcDateTime;
            rows = rows.Where(h => h.StartedAt < end);
        }
        var total = await rows.CountAsync(cancellationToken);
        if (total == 0 || skip >= total) return ([], total);

        // The page's ids first, from the history table alone (a top-N sort, no join per row), then the joins for those rows
        // only: measured on 100 000 rows, 84 ms; no index on StartedAt is needed.
        var ids = await rows.OrderByDescending(h => h.StartedAt).ThenByDescending(h => h.Id).Skip(skip).Take(take).Select(h => h.Id)
                            .ToListAsync(cancellationToken);
        var page = await (from h in db.PlaybackHistory.AsNoTracking()
                          where ids.Contains(h.Id)
                          join i in db.CatalogItems on h.CatalogItemId equals i.Id into titles
                          from i in titles.DefaultIfEmpty()
                          join show in db.CatalogItems on i.GrandparentId equals show.Id into shows
                          from show in shows.DefaultIfEmpty()
                          join u in db.PlayerUsers on h.PlayerUserId equals u.Id into users
                          from u in users.DefaultIfEmpty()
                          join d in db.PlayerDevices on h.DeviceId equals d.Id into devices
                          from d in devices.DefaultIfEmpty()
                          select new
                          {
                              h.Id, h.PlayerUserId, DisplayName = u == null ? null : u.DisplayName, Username = u == null ? null : u.Username,
                              h.DeviceId, DeviceName = d == null ? null : d.Name, Platform = d == null ? null : d.Platform,
                              h.CatalogItemId, Type = i == null ? (CatalogItemType?)null : i.Type, h.TitleSnapshot,
                              ShowTitle = show != null ? show.Title : i != null ? i.ArtistName : null,
                              Season = i == null ? null : i.ParentIndex, Episode = i == null ? null : i.Index,
                              h.LibraryFileId, h.StartedAt, h.EndedAt, h.StartPosition, h.EndPosition,
                              Duration = i == null ? null : i.DurationSeconds, h.Completed, h.PlayMethod, h.VideoNode,
                          }).ToListAsync(cancellationToken);
        var order = ids.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);

        var rowsOut = page.OrderBy(r => order[r.Id]).Select(r =>
        {
            var started = DateTime.SpecifyKind(r.StartedAt, DateTimeKind.Utc);
            DateTime? ended = r.EndedAt is { } e ? DateTime.SpecifyKind(e, DateTimeKind.Utc) : null;
            var episode = r.Type == CatalogItemType.Episode;
            return new HistoryRow(
                r.Id, r.PlayerUserId, r.Username == null ? null : NameOf(r.DisplayName, r.Username), r.DeviceId, r.DeviceName, r.Platform,
                r.CatalogItemId, r.Type is { } type ? ItemSummaries.TypeName(type) : "movie", r.TitleSnapshot,
                episode || r.Type == CatalogItemType.Track ? r.ShowTitle : null, episode ? r.Season : null, episode ? r.Episode : null, r.LibraryFileId,
                started, ended, Math.Round(r.StartPosition, 1), r.EndPosition is { } end ? Math.Round(end, 1) : null,
                Math.Round(Math.Max(0, (r.EndPosition ?? r.StartPosition) - r.StartPosition), 1),
                ended is { } stop ? Math.Round(Math.Max(0, (stop - started).TotalSeconds), 1) : null,
                r.Duration is { } duration && double.IsFinite(duration) && duration > 0 ? Math.Round(duration, 1) : null,
                r.Completed, MethodName(r.PlayMethod), r.VideoNode);
        }).ToList();
        return (rowsOut, total);
    }

    /// <summary> Wire name of a play method. </summary>
    /// <param name="method"> The stored method. </param>
    public static string MethodName(PlayMethod method) => method switch
    {
        PlayMethod.DirectStream => "directStream",
        PlayMethod.Transcode    => "transcode",
        _                       => "directPlay",
    };

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static string NameOf(string? displayName, string username) => string.IsNullOrWhiteSpace(displayName) ? username : displayName;

    private int? Integer(string name, List<string> problems)
    {
        if (!Request.Query.TryGetValue(name, out var values) || string.IsNullOrEmpty(values.ToString())) return null;
        if (int.TryParse(values.ToString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)) return value;
        problems.Add($"{name} must be an integer.");
        return null;
    }

    private DateTimeOffset? Instant(string name, List<string> problems)
    {
        if (!Request.Query.TryGetValue(name, out var values) || string.IsNullOrEmpty(values.ToString())) return null;
        if (DateTimeOffset.TryParse(values.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value))
            return value;
        problems.Add($"{name} must be an ISO 8601 date and time (e.g. 2026-11-01T00:00:00Z).");
        return null;
    }
}
