using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Api.Browse;

/// <summary>
///     <c>GET /me/history</c>: the profile's <see cref="PlaybackHistory"/> rows, newest first, joined to
///     <see cref="PlayerPolicy.Items"/> — a title the profile may no longer see (a new rating limit, a library removed from
///     its access) drops out of its history and out of <c>total</c>. Rows are written by playback sessions (video)
///     and by <c>POST /items/{id}/played</c> (tracks).
/// </summary>
public static class HistoryQuery
{
    /// <summary> A page of history. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="skip"> Offset. </param>
    /// <param name="take"> Page size (≤ 200). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<PageView<HistoryEntryView>> PageAsync(MediaServerDbContext db, PlayerPrincipal principal, int skip, int take,
                                                                   CancellationToken cancellationToken)
    {
        var userId  = principal.UserId;
        var entries = from entry in db.PlaybackHistory.AsNoTracking()
                      where entry.PlayerUserId == userId
                      join item in PlayerPolicy.Items(db, principal) on entry.CatalogItemId equals item.Id
                      select entry;
        var total = await entries.CountAsync(cancellationToken);
        if (take == 0 || skip >= total) return new PageView<HistoryEntryView>([], total);

        var page = await entries.OrderByDescending(e => e.StartedAt).ThenByDescending(e => e.Id).Skip(skip).Take(take)
                                .Select(e => new { e.CatalogItemId, e.StartedAt, e.EndedAt, e.Completed }).ToListAsync(cancellationToken);
        var summaries = (await ItemSummaries.LoadAsync(db, principal, page.Select(e => e.CatalogItemId).ToList(), cancellationToken)).ToDictionary(s => s.Id);
        var items = page.Where(e => summaries.ContainsKey(e.CatalogItemId))
                        .Select(e => new HistoryEntryView(summaries[e.CatalogItemId], DateTime.SpecifyKind(e.StartedAt, DateTimeKind.Utc),
                                                          e.EndedAt is { } ended ? DateTime.SpecifyKind(ended, DateTimeKind.Utc) : null, e.Completed))
                        .ToList();
        return new PageView<HistoryEntryView>(items, total);
    }
}
