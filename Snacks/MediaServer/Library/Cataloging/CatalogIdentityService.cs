using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;

namespace Snacks.MediaServer.Library.Cataloging;

/// <summary> Why an identity operation was refused. </summary>
public enum IdentityOperationError
{
    /// <summary> No error. </summary>
    None,

    /// <summary> An item or file does not exist. </summary>
    NotFound,

    /// <summary> The items are of different types (or not leaves where a leaf is required). </summary>
    TypeMismatch,

    /// <summary> The item is <c>MatchLocked</c> and the caller did not allow touching locked items. </summary>
    Locked,

    /// <summary> The file is not linked to the source item. </summary>
    NotLinked,
}

/// <summary> Outcome of an identity operation. </summary>
/// <param name="ItemId"> The surviving / resulting item id (0 on error). </param>
/// <param name="Error"> <see cref="IdentityOperationError.None"/> on success. </param>
public sealed record IdentityOperationResult(int ItemId, IdentityOperationError Error)
{
    /// <summary> Whether the operation succeeded. </summary>
    public bool Succeeded => Error == IdentityOperationError.None;
}

/// <summary>
///     Identity primitives of the title-centric catalog, used by the scanner and by
///     the catalog matcher and Fix Match. All are transactional and run under <see cref="LibraryMutationGate"/>
///     when called through the public <c>…Async</c> methods; the <c>…CoreAsync</c> variants join a caller's
///     <see cref="CatalogWriteSession"/> (already inside the gate and a transaction).
///     <list type="bullet">
///         <item><see cref="MergeItemsAsync"/>(source → target): re-points file links, merges children by
///         index recursively, merges per-user state (Completed = OR; position, last-played and last file from
///         the later <c>LastPlayedAt</c>; PlayCount = sum; My List = OR with the earliest add date; a hide from
///         Continue Watching survives only if no merged play is newer), re-points history, de-duplicates
///         credits / genres / keywords / track artists, re-points aliases (<c>NewId</c> source → target),
///         deletes the source bottom-up and records <c>source → target</c>.</item>
///         <item><see cref="SplitFileAsync"/>: moves one file link from an item to another leaf of the same
///         type (user state stays on the original).</item>
///         <item><see cref="ReKeyAsync"/>: changes a root's <c>IdentityKey</c>; when another root already holds
///         the key, the re-keyed item is merged <b>into</b> that holder (the holder keeps its id).</item>
///         <item><see cref="ResolveAliasAsync"/>: follows aliases (hop-limited) to the live item.</item>
///     </list>
/// </summary>
public sealed class CatalogIdentityService
{
    /// <summary> Maximum alias hops followed (merges collapse chains, so 1 is normal). </summary>
    public const int MaxAliasHops = 16;

    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly LibraryMutationGate _gate;
    private readonly LibraryChangeNotifier _notifier;
    private readonly TimeProvider _time;

    /// <summary> Creates the service. </summary>
    public CatalogIdentityService(IDbContextFactory<MediaServerDbContext> contextFactory, LibraryMutationGate gate,
                                  LibraryChangeNotifier notifier, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(time);
        _contextFactory = contextFactory;
        _gate           = gate;
        _notifier       = notifier;
        _time           = time;
    }

    /******************************************************************
     *  Public transactional API
     ******************************************************************/

    /// <summary> Merges <paramref name="sourceId"/> into <paramref name="targetId"/> (same type). </summary>
    public Task<IdentityOperationResult> MergeItemsAsync(int sourceId, int targetId, CancellationToken cancellationToken = default)
        => RunAsync(session => MergeCoreAsync(session, sourceId, targetId, cancellationToken), cancellationToken);

    /// <summary> Moves <paramref name="fileId"/> from leaf <paramref name="fromItemId"/> to leaf <paramref name="toItemId"/>. </summary>
    public Task<IdentityOperationResult> SplitFileAsync(int fileId, int fromItemId, int toItemId, CancellationToken cancellationToken = default)
        => RunAsync(session => SplitFileCoreAsync(session, fileId, fromItemId, toItemId, cancellationToken), cancellationToken);

    /// <summary> Re-keys root <paramref name="itemId"/> to <paramref name="newKey"/>, merging into the current holder on collision. </summary>
    /// <param name="itemId"> The root to re-key. </param>
    /// <param name="newKey"> The new identity key. </param>
    /// <param name="allowLocked"> Admin fix-match: allow re-keying a <c>MatchLocked</c> item. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    public Task<IdentityOperationResult> ReKeyAsync(int itemId, string newKey, bool allowLocked = false, CancellationToken cancellationToken = default)
        => RunAsync(session => ReKeyCheckedAsync(session, itemId, newKey, allowLocked, cancellationToken), cancellationToken);

    /// <summary>
    ///     Re-keys root <paramref name="itemId"/> like <see cref="ReKeyAsync(int, string, bool, CancellationToken)"/> and then
    ///     runs <paramref name="then"/> on the surviving item <b>in the same session and transaction</b> (fix match: the
    ///     re-key and the match columns are one unit). When <paramref name="then"/> returns an error — or throws — nothing
    ///     is committed, the re-key included.
    /// </summary>
    /// <param name="itemId"> The root to re-key. </param>
    /// <param name="newKey"> The new identity key. </param>
    /// <param name="allowLocked"> Admin fix-match: allow re-keying a <c>MatchLocked</c> item. </param>
    /// <param name="then"> Continuation receiving the session and the surviving item id; DB work only (it runs under the gate). </param>
    /// <param name="cancellationToken"> Cancels the work (a cancelled unit commits nothing). </param>
    public Task<IdentityOperationResult> ReKeyAsync(int itemId, string newKey, bool allowLocked,
                                                    Func<CatalogWriteSession, int, Task<IdentityOperationResult>> then,
                                                    CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(then);
        return RunAsync(async session =>
        {
            var rekey = await ReKeyCheckedAsync(session, itemId, newKey, allowLocked, cancellationToken);
            return rekey.Succeeded ? await then(session, rekey.ItemId) : rekey;
        }, cancellationToken);
    }

    private async Task<IdentityOperationResult> ReKeyCheckedAsync(CatalogWriteSession session, int itemId, string newKey, bool allowLocked,
                                                                  CancellationToken cancellationToken)
    {
        var item = await session.Db.CatalogItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);
        if (item == null) return new IdentityOperationResult(0, IdentityOperationError.NotFound);
        if (item.MatchLocked && !allowLocked) return new IdentityOperationResult(itemId, IdentityOperationError.Locked);
        // A refused merge on collision (e.g. a movie re-keyed onto a show's key) rolls the whole unit back.
        return await ReKeyCoreAsync(session, itemId, newKey, allowLocked, cancellationToken);
    }

    /// <summary>
    ///     Resolves <paramref name="itemId"/> through <c>CatalogItemAliases</c> (at most <see cref="MaxAliasHops"/>
    ///     hops). Returns the live item id, or <see langword="null"/> when neither the item nor an alias chain
    ///     to a live item exists. Read-only (no gate).
    /// </summary>
    public async Task<int?> ResolveAliasAsync(int itemId, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await ResolveAliasAsync(db, itemId, cancellationToken);
    }

    /// <summary> <see cref="ResolveAliasAsync(int, CancellationToken)"/> on a caller's context. </summary>
    public static async Task<int?> ResolveAliasAsync(MediaServerDbContext db, int itemId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var current = itemId;
        for (var hop = 0; hop <= MaxAliasHops; hop++)
        {
            if (await db.CatalogItems.AsNoTracking().AnyAsync(i => i.Id == current, cancellationToken)) return current;
            var next = await db.CatalogItemAliases.AsNoTracking().Where(a => a.OldId == current)
                               .Select(a => (int?)a.NewId).FirstOrDefaultAsync(cancellationToken);
            if (next == null) return null;
            current = next.Value;
        }
        return null;
    }

    private async Task<IdentityOperationResult> RunAsync(Func<CatalogWriteSession, Task<IdentityOperationResult>> work, CancellationToken cancellationToken)
    {
        using var _ = await _gate.EnterAsync(cancellationToken);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var session = new CatalogWriteSession(db, _time.GetUtcNow().UtcDateTime);
        var result = await work(session);
        if (!result.Succeeded)
        {
            await tx.RollbackAsync(cancellationToken);
            return result;
        }
        var revisions = await session.CommitAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        _notifier.Publish(revisions, session.ChangedItems);
        return result;
    }

    /******************************************************************
     *  Merge
     ******************************************************************/

    /// <summary> Merge inside a caller's session (transaction already open). </summary>
    public async Task<IdentityOperationResult> MergeCoreAsync(CatalogWriteSession session, int sourceId, int targetId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (sourceId == targetId) return new IdentityOperationResult(targetId, IdentityOperationError.None);
        var db = session.Db;
        await db.SaveChangesAsync(cancellationToken);

        var source = await db.CatalogItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == sourceId, cancellationToken);
        var target = await db.CatalogItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == targetId, cancellationToken);
        if (source == null || target == null) return new IdentityOperationResult(0, IdentityOperationError.NotFound);
        if (source.Type != target.Type) return new IdentityOperationResult(0, IdentityOperationError.TypeMismatch);

        await MergeRecursiveAsync(session, source, target, cancellationToken);
        // Re-parented seasons and episodes carry the surviving show's rating, whoever writes next.
        if (target.Type == CatalogItemType.Show)
            await CatalogWriter.InheritRatingsAsync(db, targetId, session.Now, cancellationToken);
        session.InvalidateCaches();
        return new IdentityOperationResult(targetId, IdentityOperationError.None);
    }

    private async Task MergeRecursiveAsync(CatalogWriteSession session, CatalogItem source, CatalogItem target, CancellationToken cancellationToken)
    {
        var db = session.Db;
        int s = source.Id, t = target.Id;

        // 1. Children: merge by index, else re-parent under the target.
        var sourceChildren = await db.CatalogItems.AsNoTracking().Where(c => c.ParentId == s).ToListAsync(cancellationToken);
        if (sourceChildren.Count > 0)
        {
            var targetChildren = await db.CatalogItems.AsNoTracking().Where(c => c.ParentId == t).ToListAsync(cancellationToken);
            foreach (var child in sourceChildren)
            {
                // The exact position first, so a recording repeated at two positions never collapses.
                var match = targetChildren.FirstOrDefault(c => SameChild(child, c, exact: true))
                            ?? targetChildren.FirstOrDefault(c => SameChild(child, c, exact: false));
                if (match != null)
                {
                    await MergeRecursiveAsync(session, child, match, cancellationToken);
                }
                else
                {
                    await db.CatalogItems.Where(i => i.Id == child.Id).ExecuteUpdateAsync(u => u
                        .SetProperty(i => i.ParentId, t)
                        .SetProperty(i => i.GrandparentId, target.ParentId), cancellationToken);
                    await db.CatalogItems.Where(i => i.ParentId == child.Id).ExecuteUpdateAsync(u => u
                        .SetProperty(i => i.GrandparentId, t), cancellationToken);
                    targetChildren.Add(child);
                }
            }
        }
        // Anything still hanging off the source as grandparent sits under a child that moved to the target.
        await db.CatalogItems.Where(i => i.GrandparentId == s).ExecuteUpdateAsync(u => u.SetProperty(i => i.GrandparentId, t), cancellationToken);

        // 2. File links (drop duplicates instead of violating the PK).
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM "CatalogItemFiles" WHERE "CatalogItemId" = {s}
              AND "LibraryFileId" IN (SELECT "LibraryFileId" FROM "CatalogItemFiles" WHERE "CatalogItemId" = {t})
            """, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "CatalogItemFiles" SET "CatalogItemId" = {t} WHERE "CatalogItemId" = {s}""", cancellationToken);

        // 3. Per-user state, and what the watch-history import marked (its un-watch protection follows the title).
        await MergeUserStateAsync(session, s, t, cancellationToken);
        await RepointLinkAsync(db, "WatchImportMarks", "CatalogItemId", "PlayerUserId", s, t, cancellationToken);

        // 4. History follows the title.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "PlaybackHistory" SET "CatalogItemId" = {t} WHERE "CatalogItemId" = {s}""", cancellationToken);

        // 5. Metadata link tables (dedupe, then re-point).
        await RepointLinkAsync(db, "ItemGenres", "CatalogItemId", "GenreId", s, t, cancellationToken);
        await RepointLinkAsync(db, "ItemKeywords", "CatalogItemId", "KeywordId", s, t, cancellationToken);
        await RepointLinkAsync(db, "TrackArtists", "TrackId", "ArtistId", s, t, cancellationToken);
        await RepointLinkAsync(db, "TrackArtists", "ArtistId", "TrackId", s, t, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM "Credits" WHERE "CatalogItemId" = {s} AND EXISTS (
              SELECT 1 FROM "Credits" k WHERE k."CatalogItemId" = {t} AND k."PersonId" = "Credits"."PersonId" AND k."Kind" = "Credits"."Kind"
                AND IFNULL(k."Character", '') = IFNULL("Credits"."Character", '') AND IFNULL(k."Job", '') = IFNULL("Credits"."Job", ''))
            """, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "Credits" SET "CatalogItemId" = {t} WHERE "CatalogItemId" = {s}""", cancellationToken);

        // 6. Provider ids the target lacks; a manual lock on either side survives.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "CatalogItems" SET
              "TmdbId" = COALESCE("TmdbId", {source.TmdbId}),
              "ImdbId" = COALESCE("ImdbId", {source.ImdbId}),
              "TvdbId" = COALESCE("TvdbId", {source.TvdbId}),
              "MusicBrainzId" = COALESCE("MusicBrainzId", {source.MusicBrainzId}),
              "MusicBrainzMatchId" = COALESCE("MusicBrainzMatchId", {source.MusicBrainzMatchId}),
              "MatchLocked" = ("MatchLocked" OR {source.MatchLocked}),
              "UpdatedAt" = {session.Now}
            WHERE "Id" = {t}
            """, cancellationToken);

        // 7. Aliases: everything that pointed at the source now points at the target, then source → target.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "CatalogItemAliases" SET "NewId" = {t} WHERE "NewId" = {s}""", cancellationToken);

        // 8. Delete the source (no children, state, history or aliases point at it any more).
        await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "CatalogItems" WHERE "Id" = {s}""", cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""INSERT INTO "CatalogItemAliases" ("OldId", "NewId") VALUES ({s}, {t})""", cancellationToken);

        session.Dirty.Add(t);
        if (source.ParentId != null) session.Dirty.Add(source.ParentId.Value);
        session.Dirty.Remove(s);
    }

    /// <summary>
    ///     Whether two children of merged parents are the same identity: season by index; episode by number, or
    ///     by title when unnumbered; track by (disc, number) plus the normalized title — or, when not
    ///     <paramref name="exact"/>, plus the recording MBID (a re-titled track). A recording MBID alone never
    ///     matches: a deluxe edition may carry one recording at two positions.
    /// </summary>
    private static bool SameChild(CatalogItem a, CatalogItem b, bool exact)
    {
        if (a.Type != b.Type) return false;
        return a.Type switch
        {
            CatalogItemType.Season  => a.Index == b.Index,
            CatalogItemType.Episode => a.ParentIndex == b.ParentIndex
                                       && (a.Index != null ? a.Index == b.Index : b.Index == null && a.NormalizedTitle == b.NormalizedTitle),
            CatalogItemType.Track   => a.ParentIndex == b.ParentIndex && a.Index == b.Index
                                       && (a.NormalizedTitle == b.NormalizedTitle
                                           || !exact && a.MusicBrainzId != null && a.MusicBrainzId == b.MusicBrainzId),
            // Albums carry their own unique keys: an artist merge re-parents them.
            _ => false,
        };
    }

    private static async Task RepointLinkAsync(MediaServerDbContext db, string table, string itemColumn, string otherColumn, int s, int t,
                                               CancellationToken cancellationToken)
    {
        // Table/column names are constants from this class, never input.
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync(
            $"DELETE FROM \"{table}\" WHERE \"{itemColumn}\" = {{0}} AND \"{otherColumn}\" IN (SELECT \"{otherColumn}\" FROM \"{table}\" WHERE \"{itemColumn}\" = {{1}})",
            [s, t], cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            $"UPDATE \"{table}\" SET \"{itemColumn}\" = {{0}} WHERE \"{itemColumn}\" = {{1}}", [t, s], cancellationToken);
#pragma warning restore EF1002
    }

    private static async Task MergeUserStateAsync(CatalogWriteSession session, int s, int t, CancellationToken cancellationToken)
    {
        var db = session.Db;
        var rows = await db.UserItemStates.AsNoTracking().Where(r => r.CatalogItemId == s || r.CatalogItemId == t).ToListAsync(cancellationToken);
        foreach (var user in rows.GroupBy(r => r.PlayerUserId))
        {
            var fromSource = user.FirstOrDefault(r => r.CatalogItemId == s);
            if (fromSource == null) continue;
            var onTarget = user.FirstOrDefault(r => r.CatalogItemId == t);
            if (onTarget == null)
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""UPDATE "UserItemStates" SET "CatalogItemId" = {t} WHERE "PlayerUserId" = {user.Key} AND "CatalogItemId" = {s}""", cancellationToken);
                continue;
            }

            var merged = MergeStates(onTarget, fromSource, session.Now);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM "UserItemStates" WHERE "PlayerUserId" = {user.Key} AND "CatalogItemId" = {s}""", cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "UserItemStates" SET "PositionSeconds" = {merged.PositionSeconds}, "Completed" = {merged.Completed},
                  "PlayCount" = {merged.PlayCount}, "LastPlayedAt" = {merged.LastPlayedAt}, "LastFileId" = {merged.LastFileId},
                  "InMyList" = {merged.InMyList}, "MyListAddedAt" = {merged.MyListAddedAt},
                  "HiddenFromContinueAt" = {merged.HiddenFromContinueAt}, "UpdatedAt" = {merged.UpdatedAt}
                WHERE "PlayerUserId" = {user.Key} AND "CatalogItemId" = {t}
                """, cancellationToken);
        }
    }

    /// <summary>
    ///     The per-user merge of two state rows of one user (pure; exposed for tests and the player API):
    ///     Completed = OR; PositionSeconds / LastPlayedAt / LastFileId from the row played later (a row never
    ///     played counts as earliest; ties keep the target); PlayCount = sum; InMyList = OR with the earliest
    ///     MyListAddedAt of the rows in the list; HiddenFromContinueAt = the latest hide, dropped when the
    ///     merged LastPlayedAt is newer than it.
    /// </summary>
    /// <param name="target"> The surviving item's row. </param>
    /// <param name="source"> The merged-away item's row. </param>
    /// <param name="now"> Timestamp for <c>UpdatedAt</c>. </param>
    public static UserItemState MergeStates(UserItemState target, UserItemState source, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(source);
        var later = (source.LastPlayedAt ?? DateTime.MinValue) > (target.LastPlayedAt ?? DateTime.MinValue) ? source : target;
        var inList = target.InMyList || source.InMyList;
        DateTime? listAdded = null;
        foreach (var row in new[] { target, source })
            if (row.InMyList && row.MyListAddedAt != null && (listAdded == null || row.MyListAddedAt < listAdded))
                listAdded = row.MyListAddedAt;
        if (inList && listAdded == null) listAdded = target.MyListAddedAt ?? source.MyListAddedAt;

        DateTime? hidden = target.HiddenFromContinueAt > source.HiddenFromContinueAt || source.HiddenFromContinueAt == null
            ? target.HiddenFromContinueAt : source.HiddenFromContinueAt;
        if (hidden != null && later.LastPlayedAt != null && later.LastPlayedAt > hidden) hidden = null;

        return new UserItemState
        {
            PlayerUserId         = target.PlayerUserId,
            CatalogItemId        = target.CatalogItemId,
            Completed            = target.Completed || source.Completed,
            PositionSeconds      = later.PositionSeconds,
            LastPlayedAt         = later.LastPlayedAt,
            LastFileId           = later.LastFileId,
            PlayCount            = target.PlayCount + source.PlayCount,
            InMyList             = inList,
            MyListAddedAt        = inList ? listAdded : null,
            HiddenFromContinueAt = hidden,
            UpdatedAt            = now,
        };
    }

    /******************************************************************
     *  Split & re-key
     ******************************************************************/

    /// <summary> Split inside a caller's session. </summary>
    public static async Task<IdentityOperationResult> SplitFileCoreAsync(CatalogWriteSession session, int fileId, int fromItemId, int toItemId,
                                                                         CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var db = session.Db;
        await db.SaveChangesAsync(cancellationToken);
        var from = await db.CatalogItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == fromItemId, cancellationToken);
        var to   = await db.CatalogItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == toItemId, cancellationToken);
        if (from == null || to == null) return new IdentityOperationResult(0, IdentityOperationError.NotFound);
        if (from.Type != to.Type || !CatalogRollups.IsLeaf(from.Type)) return new IdentityOperationResult(0, IdentityOperationError.TypeMismatch);
        if (!await db.CatalogItemFiles.AnyAsync(l => l.CatalogItemId == fromItemId && l.LibraryFileId == fileId, cancellationToken))
            return new IdentityOperationResult(0, IdentityOperationError.NotLinked);
        if (fromItemId == toItemId) return new IdentityOperationResult(toItemId, IdentityOperationError.None);

        await CatalogWriter.UnlinkAsync(session, fromItemId, fileId, cancellationToken);
        if (!await db.CatalogItemFiles.AnyAsync(l => l.CatalogItemId == toItemId && l.LibraryFileId == fileId, cancellationToken))
        {
            db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = toItemId, LibraryFileId = fileId });
            await db.SaveChangesAsync(cancellationToken);
        }
        session.Dirty.Add(fromItemId);
        session.Dirty.Add(toItemId);
        return new IdentityOperationResult(toItemId, IdentityOperationError.None);
    }

    /// <summary>
    ///     Re-key inside a caller's session. On success <see cref="IdentityOperationResult.ItemId"/> is the
    ///     surviving id: the item itself, or the current holder of <paramref name="newKey"/> after merging the
    ///     item into it. A refused merge (<see cref="IdentityOperationError.TypeMismatch"/>), a missing item or a
    ///     <c>MatchLocked</c> item without <paramref name="allowLocked"/> is returned as an error and changes
    ///     nothing — the caller must not commit on an error (the public <see cref="ReKeyAsync"/> rolls back).
    /// </summary>
    public async Task<IdentityOperationResult> ReKeyCoreAsync(CatalogWriteSession session, int itemId, string newKey, bool allowLocked,
                                                              CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(newKey);
        var db = session.Db;
        await db.SaveChangesAsync(cancellationToken);
        var item = await db.CatalogItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);
        if (item == null) return new IdentityOperationResult(0, IdentityOperationError.NotFound);
        if (item.IdentityKey == newKey) return new IdentityOperationResult(itemId, IdentityOperationError.None);
        if (item.MatchLocked && !allowLocked) return new IdentityOperationResult(itemId, IdentityOperationError.Locked);

        var holder = await db.CatalogItems.AsNoTracking().Where(i => i.IdentityKey == newKey).Select(i => (int?)i.Id).FirstOrDefaultAsync(cancellationToken);
        if (holder != null)
            return await MergeCoreAsync(session, itemId, holder.Value, cancellationToken);

        await db.CatalogItems.Where(i => i.Id == itemId).ExecuteUpdateAsync(u => u
            .SetProperty(i => i.IdentityKey, newKey)
            .SetProperty(i => i.UpdatedAt, session.Now), cancellationToken);
        session.InvalidateCaches();
        session.Dirty.Add(itemId);
        return new IdentityOperationResult(itemId, IdentityOperationError.None);
    }
}
