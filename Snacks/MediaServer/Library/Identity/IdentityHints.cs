using Microsoft.Extensions.Logging.Abstractions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Classification;

namespace Snacks.MediaServer.Library.Identity;

/******************************************************************
 *  Identity pre-resolution
 *
 *  Before the scanner creates a local movie/show root it asks the
 *  network-free hint sources for a provider id, so the local → tmdb
 *  re-key is the exception. Sources are composed in ascending Order:
 *
 *    100  FileNameIdentityHintSource  pure, here
 *    200  BoundSiblingHintSource      adapter here; IBoundSiblingLookup
 *                                     implemented against the DB (Cataloging)
 *    300  Arr cached lists            the catalog matcher (Catalog/Arr)
 *
 *  Sources never call the network and never throw for "no hint".
 ******************************************************************/

/// <summary> How much a hint can be trusted. Higher wins; ties go to the lower <see cref="IIdentityHintSource.Order"/>. </summary>
public enum IdentityHintConfidence
{
    /// <summary> Weak evidence; the catalog matcher should confirm before binding. </summary>
    Low = 1,

    /// <summary> Plausible evidence (e.g. a fuzzy cached-list match). </summary>
    Medium = 2,

    /// <summary> Strong evidence (an already-bound sibling, an exact Arr file match). </summary>
    High = 3,

    /// <summary> An explicit id the user wrote into the path (<c>{tmdb-603}</c>). </summary>
    Exact = 4,
}

/// <summary> A provider-id hint for one classified video file. </summary>
/// <param name="Kind"> Movie or show (episodes hint their show). </param>
/// <param name="TmdbId"> TMDB id, when known. </param>
/// <param name="ImdbId"> IMDb id (<c>tt…</c>), when known; the catalog matcher translates it to TMDB. </param>
/// <param name="TvdbId"> TheTVDB id, when known; the catalog matcher translates it to TMDB. </param>
/// <param name="Confidence"> Trust level. </param>
/// <param name="Source"> <see cref="IIdentityHintSource.Name"/> of the source. </param>
/// <param name="Evidence"> Human-readable evidence for logs and the admin UI (e.g. the tagged folder name). </param>
public sealed record IdentityHint(
    VideoItemKind Kind, int? TmdbId, string? ImdbId, int? TvdbId, IdentityHintConfidence Confidence, string Source, string? Evidence = null)
{
    /// <summary> <see langword="true"/> when the hint carries any id. </summary>
    public bool HasAnyId => TmdbId is > 0 || ImdbId != null || TvdbId is > 0;
}

/// <summary> What a hint source is asked about. </summary>
/// <param name="LibraryId"> The scanned library (sources scope DB/Arr lookups to it). </param>
/// <param name="Classification"> The file's path classification (<see cref="VideoPathClassifier.Classify"/>). </param>
public sealed record IdentityHintRequest(int LibraryId, VideoClassification Classification)
{
    /// <summary>
    ///     The caller's unit-of-work context (the scanner's open batch transaction), when there is one. DB-backed
    ///     sources query through it so they see rows written earlier in the same uncommitted batch — a separate
    ///     connection cannot under WAL. Sources must not dispose, save or track through it.
    /// </summary>
    public MediaServerDbContext? Db { get; init; }
}

/// <summary>
///     A network-free source of provider-id hints. Implementations must be cheap (in-memory or one
///     indexed DB query), must not call the network, and return <see langword="null"/> when they know
///     nothing. Register with <c>services.TryAddEnumerable(ServiceDescriptor.Singleton&lt;IIdentityHintSource, T&gt;())</c>.
/// </summary>
public interface IIdentityHintSource
{
    /// <summary> Composition order (ascending): 100 file name, 200 bound sibling, 300 Arr. </summary>
    int Order { get; }

    /// <summary> Short source name recorded in <see cref="IdentityHint.Source"/> (<c>filename</c>, <c>sibling</c>, <c>arr</c>). </summary>
    string Name { get; }

    /// <summary> Returns a hint for the request, or <see langword="null"/>. </summary>
    /// <param name="request"> The classified file. </param>
    /// <param name="cancellationToken"> Cancels the lookup. </param>
    ValueTask<IdentityHint?> GetHintAsync(IdentityHintRequest request, CancellationToken cancellationToken);
}

/******************************************************************
 *  Source 100: ids written into file/folder names
 ******************************************************************/

/// <summary>
///     Hints from <c>{tmdb-N}</c>, <c>[tmdbid-N]</c>, <c>{imdb-ttN}</c>, <c>{tvdb-N}</c> tags in the file
///     name or its movie/series folder (<see cref="VideoClassification.Ids"/>). A TMDB tag is
///     <see cref="IdentityHintConfidence.Exact"/>; an IMDb/TVDB-only tag is
///     <see cref="IdentityHintConfidence.High"/> (it still needs the catalog matcher's translation to a TMDB id). Pure.
/// </summary>
public sealed class FileNameIdentityHintSource : IIdentityHintSource
{
    /// <inheritdoc />
    public int Order => 100;

    /// <inheritdoc />
    public string Name => "filename";

    /// <inheritdoc />
    public ValueTask<IdentityHint?> GetHintAsync(IdentityHintRequest request, CancellationToken cancellationToken)
        => ValueTask.FromResult(GetHint(request.Classification));

    /// <summary> The synchronous core (also used directly by tests). </summary>
    /// <param name="classification"> The classified file. </param>
    public IdentityHint? GetHint(VideoClassification classification)
    {
        ArgumentNullException.ThrowIfNull(classification);
        var ids = classification.Ids;
        if (ids.IsEmpty) return null;
        var confidence = ids.TmdbId is > 0 ? IdentityHintConfidence.Exact : IdentityHintConfidence.High;
        return new IdentityHint(classification.Kind, ids.TmdbId, ids.ImdbId, ids.TvdbId, confidence, Name, classification.IdsSource);
    }
}

/******************************************************************
 *  Source 200: an already-bound sibling (contract; Cataloging implements the lookup)
 ******************************************************************/

/// <summary>
///     What <see cref="IBoundSiblingLookup"/> is asked. A sibling counts only when it is in the same
///     title-specific folder, so a flat folder of unrelated movies never lends one movie's id to another.
/// </summary>
/// <param name="LibraryId"> The scanned library. </param>
/// <param name="Kind"> Movie or episode. </param>
/// <param name="ItemFolder">
///     The movie folder or series folder (<see cref="VideoClassification.ItemFolder"/>). When
///     <see langword="null"/> (a file loose in a root or a shared folder), only siblings with the same
///     <paramref name="LocalRootKey"/> in <paramref name="Directory"/> may answer.
/// </param>
/// <param name="Directory"> The file's directory. </param>
/// <param name="LocalRootKey"> The file's local root key (<see cref="VideoClassification.LocalRootKey"/>). </param>
/// <param name="PartNumber"> Stacked part of the asking file (siblings of other parts still share the TMDB id). </param>
public sealed record BoundSiblingQuery(int LibraryId, VideoItemKind Kind, string? ItemFolder, string Directory, string LocalRootKey, int? PartNumber)
{
    /// <summary> <see cref="IdentityHintRequest.Db"/>: the caller's context, used instead of a new one when set. </summary>
    public MediaServerDbContext? Db { get; init; }
}

/// <summary> An already-bound sibling's root. </summary>
/// <param name="CatalogItemId"> The sibling's root item (movie or show). </param>
/// <param name="TmdbId"> Its TMDB id. </param>
/// <param name="ImdbId"> Its IMDb id, if stored. </param>
/// <param name="Evidence"> E.g. the sibling's path, for logs. </param>
public sealed record BoundSibling(int CatalogItemId, int TmdbId, string? ImdbId, string? Evidence);

/// <summary>
///     DB-backed lookup for <see cref="BoundSiblingHintSource"/>, implemented in Cataloging against
///     <c>mediaserver.db</c>. Contract:
///     <list type="bullet">
///         <item>Consider only available <c>LibraryFile</c>s of <see cref="BoundSiblingQuery.LibraryId"/> linked
///         (<c>CatalogItemFile</c>) to a leaf whose root has <c>TmdbId</c> set and the same root type
///         (movie for <see cref="VideoItemKind.Movie"/>, show for <see cref="VideoItemKind.Episode"/>).</item>
///         <item>Movies: a sibling in <see cref="BoundSiblingQuery.ItemFolder"/> (same directory, or a disc
///         sub-folder of it), or without an item folder in the same directory — in both cases only one whose
///         classification gives the same <see cref="BoundSiblingQuery.LocalRootKey"/> (ignoring the stacked
///         part): a folder without a year may hold two films of one title.</item>
///         <item>Episodes: any file under the same series folder (<see cref="BoundSiblingQuery.ItemFolder"/>);
///         without one, a file in the same directory with the same local show key.</item>
///         <item>When siblings disagree (two TMDB ids), return <see langword="null"/>.</item>
///         <item>One indexed query (<c>LibraryFiles.Directory</c>); never throws for "not found".</item>
///     </list>
/// </summary>
public interface IBoundSiblingLookup
{
    /// <summary> Finds the bound sibling for <paramref name="query"/>, or <see langword="null"/>. </summary>
    /// <param name="query"> The asking file. </param>
    /// <param name="cancellationToken"> Cancels the query. </param>
    ValueTask<BoundSibling?> FindAsync(BoundSiblingQuery query, CancellationToken cancellationToken);
}

/// <summary>
///     Adapts <see cref="IBoundSiblingLookup"/> into a hint source (<see cref="IdentityHintConfidence.High"/>).
///     Registered together with an <see cref="IBoundSiblingLookup"/>:
///     <c>services.TryAddSingleton&lt;IBoundSiblingLookup, …&gt;()</c> plus
///     <c>services.TryAddEnumerable(ServiceDescriptor.Singleton&lt;IIdentityHintSource, BoundSiblingHintSource&gt;())</c>.
/// </summary>
/// <param name="lookup"> The DB-backed lookup. </param>
public sealed class BoundSiblingHintSource(IBoundSiblingLookup lookup) : IIdentityHintSource
{
    /// <inheritdoc />
    public int Order => 200;

    /// <inheritdoc />
    public string Name => "sibling";

    /// <inheritdoc />
    public async ValueTask<IdentityHint?> GetHintAsync(IdentityHintRequest request, CancellationToken cancellationToken)
    {
        var classification = request.Classification;
        var query = new BoundSiblingQuery(request.LibraryId, classification.Kind, classification.ItemFolder,
                                          classification.Directory, classification.LocalRootKey, classification.PartNumber)
        {
            Db = request.Db,
        };
        var sibling = await lookup.FindAsync(query, cancellationToken).ConfigureAwait(false);
        return sibling is not { TmdbId: > 0 }
            ? null
            : new IdentityHint(classification.Kind, sibling.TmdbId, sibling.ImdbId, null, IdentityHintConfidence.High, Name, sibling.Evidence);
    }
}

/******************************************************************
 *  Composition
 ******************************************************************/

/// <summary> Outcome of <see cref="IdentityHintResolver.ResolveAsync"/>. </summary>
/// <param name="Best">
///     The chosen hint: the highest-confidence hint with a TMDB id (ties → lowest source order); when no
///     source knows a TMDB id, the highest-confidence hint with an IMDb/TVDB id for the catalog matcher to translate;
///     <see langword="null"/> when nobody knows anything.
/// </param>
/// <param name="All"> Every hint returned, in source order (evidence for logs/admin). </param>
public sealed record IdentityHintResult(IdentityHint? Best, IReadOnlyList<IdentityHint> All)
{
    /// <summary> No hint at all. </summary>
    public static IdentityHintResult None { get; } = new(null, []);

    /// <summary> TMDB id of <see cref="Best"/>, if any. </summary>
    public int? TmdbId => Best?.TmdbId is > 0 ? Best.TmdbId : null;
}

/// <summary>
///     Ordered composition of every registered <see cref="IIdentityHintSource"/>. Skips non-main files
///     (extras, trailers, samples), ignores hints for the wrong kind, stops at the first
///     <see cref="IdentityHintConfidence.Exact"/> TMDB hint, and isolates failing sources (logged, skipped).
///     <para>
///     The caller turns a hint into a root key with <see cref="VideoClassification.RootKeyFor"/>, which
///     keeps a stacked part's <c>:part:{n}</c> suffix, so a <c>{tmdb-N}</c> tag on <c>cd1</c>/<c>cd2</c>
///     still yields two items. Hints never override a <c>MatchLocked</c> item or an existing binding —
///     the scanner asks only before creating a new local root (an identity, once set, stays).
///     </para>
/// </summary>
public sealed class IdentityHintResolver
{
    private readonly IReadOnlyList<IIdentityHintSource> _sources;
    private readonly ILogger<IdentityHintResolver> _logger;

    /// <summary> Creates the resolver over the registered sources. </summary>
    /// <param name="sources"> All registered sources (any order; sorted by <see cref="IIdentityHintSource.Order"/>, then name). </param>
    /// <param name="logger"> Logger for failing sources; <see langword="null"/> = no logging. </param>
    public IdentityHintResolver(IEnumerable<IIdentityHintSource> sources, ILogger<IdentityHintResolver>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _sources = sources.OrderBy(source => source.Order).ThenBy(source => source.Name, StringComparer.Ordinal).ToList();
        _logger = logger ?? NullLogger<IdentityHintResolver>.Instance;
    }

    /// <summary> The sources in composition order. </summary>
    public IReadOnlyList<IIdentityHintSource> Sources => _sources;

    /// <summary> Asks the sources in order and picks the best hint. </summary>
    /// <param name="request"> The classified file. </param>
    /// <param name="cancellationToken"> Cancels the lookups. </param>
    public async ValueTask<IdentityHintResult> ResolveAsync(IdentityHintRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var classification = request.Classification;
        if (classification.Role != VideoFileRole.Main) return IdentityHintResult.None;

        var hints = new List<IdentityHint>();
        foreach (var source in _sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IdentityHint? hint;
            try
            {
                hint = await source.GetHintAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Identity hint source {Source} failed for {Path}", source.Name, classification.Path);
                continue;
            }

            if (hint == null || !hint.HasAnyId || hint.Kind != classification.Kind) continue;
            hints.Add(hint);
            if (hint is { TmdbId: > 0, Confidence: IdentityHintConfidence.Exact }) break;
        }

        return new IdentityHintResult(Choose(hints), hints);
    }

    /// <summary> Best hint per <see cref="IdentityHintResult.Best"/>'s rule (hints in source order). </summary>
    /// <param name="hints"> Hints in source order. </param>
    public static IdentityHint? Choose(IReadOnlyList<IdentityHint> hints)
    {
        IdentityHint? best = null;
        foreach (var hint in hints.Where(hint => hint.TmdbId is > 0))
            if (best == null || hint.Confidence > best.Confidence) best = hint;
        if (best != null) return best;
        foreach (var hint in hints.Where(hint => hint.HasAnyId))
            if (best == null || hint.Confidence > best.Confidence) best = hint;
        return best;
    }
}
