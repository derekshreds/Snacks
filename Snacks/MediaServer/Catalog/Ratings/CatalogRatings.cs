using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Events;
using Snacks.MediaServer.Library.Cataloging;

namespace Snacks.MediaServer.Catalog.Ratings;

/// <summary>
///     The certifications a movie or show root keeps (<c>CatalogItem.CertificationsJson</c>) so its rating can be resolved
///     again locally — no provider call — when the administrator changes the rating country (a profile
///     limit must never be judged against the old country's rating, and locked titles are never re-fetched).
///     <para><b>Stored form:</b> <c>{"US":"PG-13","GB":"12A"}</c> — per supported country, the most restrictive
///     certification on that country's ladder for the item's rating system (canonical labels, at most nine entries).</para>
/// </summary>
public static class CatalogRatings
{
    /// <summary> Roots re-rated per gated transaction. </summary>
    internal const int ReRateBatchSize = 200;

    /// <summary> Longest stored form (the column's width). </summary>
    public const int MaxJsonLength = 1024;

    /******************************************************************
     *  Stored form
     ******************************************************************/

    /// <summary>
    ///     The stored form of <paramref name="certifications"/> for <paramref name="system"/>: the recognized certification
    ///     of each supported country; <see langword="null"/> when there is none (or for music).
    /// </summary>
    /// <param name="system"> The root's rating system (movie or tv). </param>
    /// <param name="certifications"> The provider's certifications. </param>
    public static string? Serialize(RatingSystem system, IEnumerable<MetadataCertification>? certifications)
    {
        if (system == RatingSystem.None || certifications == null) return null;
        var list = certifications as IReadOnlyCollection<MetadataCertification> ?? certifications.ToList();
        var stored = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var country in CertificationLadder.Countries)
        {
            var resolved = CertificationLadder.Resolve(system, list, country);
            if (resolved.ContentRating != null && string.Equals(resolved.Country, country, StringComparison.Ordinal))
                stored[country] = resolved.ContentRating;
        }
        if (stored.Count == 0) return null;
        var json = JsonSerializer.Serialize(stored);
        return json.Length <= MaxJsonLength ? json : null;
    }

    /// <summary> The certifications of a stored form (empty when <see langword="null"/> or unreadable). </summary>
    /// <param name="json"> <c>CatalogItem.CertificationsJson</c>. </param>
    public static IReadOnlyList<MetadataCertification> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return stored == null ? [] : stored.Select(pair => new MetadataCertification(pair.Key, pair.Value)).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /******************************************************************
     *  Re-rating
     ******************************************************************/

    /// <summary>
    ///     Resolves the rating of every movie and show root that has stored certifications again for
    ///     <paramref name="country"/> — locked titles included (a rating is never an administrator's choice) — and copies
    ///     each changed show's rating to its seasons and episodes. Reads outside the gate; writes only changed rows, in
    ///     short gated transactions of <see cref="ReRateBatchSize"/>, and publishes them. Network-free.
    /// </summary>
    /// <param name="contextFactory"> Database. </param>
    /// <param name="gate"> The catalog write gate. </param>
    /// <param name="notifier"> Change events. </param>
    /// <param name="country"> The rating country now in effect. </param>
    /// <param name="now"> <c>UpdatedAt</c> of changed rows. </param>
    /// <param name="cancellationToken"> Cancels the work (batches already committed stay). </param>
    /// <returns> Roots whose rating changed. </returns>
    public static async Task<int> ReRateAsync(IDbContextFactory<MediaServerDbContext> contextFactory, LibraryMutationGate gate, LibraryChangeNotifier notifier,
                                             string country, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(notifier);

        // 1. Which roots change (no gate: a read).
        var changes = new List<(int Id, CatalogItemType Type, ResolvedRating Rating)>();
        await using (var db = await contextFactory.CreateDbContextAsync(cancellationToken))
        {
            await foreach (var row in db.CatalogItems.AsNoTracking()
                                        .Where(i => i.IdentityKey != null && i.CertificationsJson != null
                                                    && (i.Type == CatalogItemType.Movie || i.Type == CatalogItemType.Show))
                                        .Select(i => new { i.Id, i.Type, i.CertificationsJson, i.ContentRating, i.RatingCountry, i.RatingSystem, i.RatingRank })
                                        .AsAsyncEnumerable().WithCancellation(cancellationToken))
            {
                var rating = CertificationLadder.Resolve(CertificationLadder.SystemFor(row.Type), Parse(row.CertificationsJson), country);
                if (rating.ContentRating != row.ContentRating || rating.Country != row.RatingCountry
                    || rating.System != row.RatingSystem || rating.Rank != row.RatingRank)
                    changes.Add((row.Id, row.Type, rating));
            }
        }

        // 2. Short gated writes; children follow their show.
        foreach (var batch in changes.Chunk(ReRateBatchSize))
        {
            IReadOnlyDictionary<int, long> revisions;
            IReadOnlyCollection<int> changed;
            using (await gate.EnterAsync(cancellationToken))
            {
                await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
                var session = new CatalogWriteSession(db, now);
                foreach (var (id, type, rating) in batch)
                {
                    var updated = await db.CatalogItems.Where(i => i.Id == id && i.Type == type).ExecuteUpdateAsync(u => u
                        .SetProperty(i => i.ContentRating, rating.ContentRating)
                        .SetProperty(i => i.RatingCountry, rating.Country)
                        .SetProperty(i => i.RatingSystem, rating.System)
                        .SetProperty(i => i.RatingRank, rating.Rank)
                        .SetProperty(i => i.UpdatedAt, now), cancellationToken);
                    if (updated == 0) continue;
                    session.ChangedItems.Add(id);
                    if (type == CatalogItemType.Show) await CatalogWriter.InheritRatingsAsync(db, id, now, cancellationToken);
                }
                revisions = await session.CommitAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
                changed = session.ChangedItems.ToList();
            }
            notifier.Publish(revisions, changed);
        }
        if (changes.Count > 0)
            Log.Information("Media server: {Count} titles re-rated for rating country {Country}", changes.Count, country);
        return changes.Count;
    }
}
