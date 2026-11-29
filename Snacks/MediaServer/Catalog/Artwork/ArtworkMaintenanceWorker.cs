using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;

namespace Snacks.MediaServer.Catalog.Artwork;

/// <summary> Every artwork key the catalog references (the garbage collector's keep-list). </summary>
public static class ArtworkReferences
{
    private static readonly Expression<Func<CatalogItem, string?>>[] ItemColumns =
    [
        item => item.PosterKey, item => item.BackdropKey, item => item.LogoKey, item => item.ThumbKey,
    ];

    /// <summary>
    ///     Distinct non-null values of <c>CatalogItem.PosterKey/BackdropKey/LogoKey/ThumbKey</c>, the keys inside
    ///     <c>CatalogItem.BackdropsJson</c> (textless backdrops), <c>Person.ProfileKey</c> and <c>MediaAsset.ArtworkKey</c> (the
    ///     preview posters and resume frames), streamed column by column (one <c>SELECT DISTINCT</c> each).
    /// </summary>
    /// <param name="db"> An open context. </param>
    /// <param name="cancellationToken"> Cancels the queries. </param>
    public static async Task<HashSet<string>> LoadAsync(MediaServerDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in ItemColumns)
            await foreach (var key in db.CatalogItems.AsNoTracking().Select(column).Where(key => key != null).Distinct()
                                        .AsAsyncEnumerable().WithCancellation(cancellationToken))
                keys.Add(key!);
        await foreach (var json in db.CatalogItems.AsNoTracking().Where(item => item.BackdropsJson != null).Select(item => item.BackdropsJson).Distinct()
                                     .AsAsyncEnumerable().WithCancellation(cancellationToken))
            keys.UnionWith(ArtworkBackdrops.Keys(json));
        await foreach (var key in db.People.AsNoTracking().Where(person => person.ProfileKey != null).Select(person => person.ProfileKey).Distinct()
                                    .AsAsyncEnumerable().WithCancellation(cancellationToken))
            keys.Add(key!);
        // The pictures the background media jobs made (motion-preview posters, resume frames).
        await foreach (var key in db.MediaAssets.AsNoTracking().Where(asset => asset.ArtworkKey != null).Select(asset => asset.ArtworkKey).Distinct()
                                    .AsAsyncEnumerable().WithCancellation(cancellationToken))
            keys.Add(key!);
        return keys;
    }
}

/// <summary>
///     Removes metadata rows nothing links to any more: people without credits (cast replaced on refresh, titles purged or
///     merged), genres and keywords without items (a language change, a purge). An orphaned person would otherwise keep
///     its profile picture referenced for ever, so the artwork store and the <c>People</c> table would grow with every
///     change of the library.
/// </summary>
public static class CatalogOrphans
{
    /// <summary> Deletes orphaned people, genres and keywords in one short gated transaction (SQL only). </summary>
    /// <param name="contextFactory"> Database. </param>
    /// <param name="gate"> The catalog write gate (a credit written concurrently is never lost: writers hold it too). </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    /// <returns> People, genres and keywords deleted. </returns>
    public static async Task<(int People, int Genres, int Keywords)> PruneAsync(IDbContextFactory<MediaServerDbContext> contextFactory, LibraryMutationGate gate,
                                                                                CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(gate);
        using (await gate.EnterAsync(cancellationToken))
        {
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var people   = await db.People.Where(p => !db.Credits.Any(c => c.PersonId == p.Id)).ExecuteDeleteAsync(cancellationToken);
            var genres   = await db.Genres.Where(g => !db.ItemGenres.Any(l => l.GenreId == g.Id)).ExecuteDeleteAsync(cancellationToken);
            var keywords = await db.Keywords.Where(k => !db.ItemKeywords.Any(l => l.KeywordId == k.Id)).ExecuteDeleteAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return (people, genres, keywords);
        }
    }
}

/// <summary>
///     Artwork housekeeping while the media server is on: two minutes after it starts and then every six hours it trims
///     the variant cache to <c>ArtworkCacheMaxMb</c>, prunes orphaned people, genres and keywords
///     (<see cref="CatalogOrphans"/>) and then removes originals nothing references any more (after the store's grace
///     period, <see cref="ArtworkStoreOptions.OriginalGrace"/>), and runs the music cover catch-up
///     (<see cref="MusicCoverService.SweepAsync"/>). Each step fails on its own: a failing step is logged and the others
///     still run.
/// </summary>
public sealed class ArtworkMaintenanceWorker : MediaServerBackgroundService
{
    private readonly IArtworkStore _store;
    private readonly MusicCoverService _covers;
    private readonly IDbContextFactory<MediaServerDbContext> _contextFactory;
    private readonly LibraryMutationGate _gate;

    /// <summary> First pass after the media server starts (2 min). </summary>
    internal static TimeSpan InitialDelay { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary> Interval between passes (6 h). </summary>
    internal static TimeSpan Interval { get; set; } = TimeSpan.FromHours(6);

    /// <summary> Creates the worker. </summary>
    public ArtworkMaintenanceWorker(MediaServerFeature feature, IArtworkStore store, MusicCoverService covers,
                                    IDbContextFactory<MediaServerDbContext> contextFactory, LibraryMutationGate gate)
        : base(feature)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(covers);
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(gate);
        _store          = store;
        _covers         = covers;
        _contextFactory = contextFactory;
        _gate           = gate;
    }

    /// <inheritdoc/>
    protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(InitialDelay, cancellationToken);
        while (true)
        {
            await RunOnceAsync(cancellationToken);
            await Task.Delay(Interval, cancellationToken);
        }
    }

    /// <summary> One pass: trim, prune orphans, collect, sweep. </summary>
    /// <param name="cancellationToken"> Cancels the pass. </param>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await StepAsync("trim the artwork cache", async () =>
        {
            var trim = await _store.TrimVariantsAsync(cancellationToken);
            if (trim.Deleted > 0)
                Log.Information("Media server: artwork cache trimmed ({Deleted} variants, {Freed} bytes freed)", trim.Deleted, trim.FreedBytes);
        }, cancellationToken);

        // Before the references are loaded: an orphaned person's profile picture is then no longer referenced.
        await StepAsync("remove orphaned people, genres and keywords", async () =>
        {
            var (people, genres, keywords) = await CatalogOrphans.PruneAsync(_contextFactory, _gate, cancellationToken);
            if (people + genres + keywords > 0)
                Log.Information("Media server: removed {People} people, {Genres} genres and {Keywords} keywords no title uses any more", people, genres, keywords);
        }, cancellationToken);

        await StepAsync("collect unreferenced artwork", async () =>
        {
            HashSet<string> referenced;
            await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
                referenced = await ArtworkReferences.LoadAsync(db, cancellationToken);
            var collected = await _store.CollectGarbageAsync(referenced, cancellationToken);
            if (collected.OriginalsDeleted > 0)
                Log.Information("Media server: removed {Count} unreferenced artwork originals ({Freed} bytes)", collected.OriginalsDeleted, collected.FreedBytes);
        }, cancellationToken);

        await StepAsync("update album covers", () => _covers.SweepAsync(cancellationToken), cancellationToken);
    }

    private static async Task StepAsync(string what, Func<Task> step, CancellationToken cancellationToken)
    {
        try
        {
            await step();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Media server: could not {What}; retrying on the next pass", what);
        }
    }
}
