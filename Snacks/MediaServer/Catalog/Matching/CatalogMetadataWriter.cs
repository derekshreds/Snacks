using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Ratings;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;

namespace Snacks.MediaServer.Catalog.Matching;

/// <summary>
///     Writes fetched metadata into the catalog inside a caller's gated <see cref="CatalogWriteSession"/> (the matcher owns these
///     columns: titles, overview, tagline, dates, runtime, rating, community rating and votes, status, last air date,
///     studio, collection, provider ids, artwork keys, colors, artwork sizes and logo tone, textless backdrops, trailers,
///     genres, keywords, people and credits, match state). It never touches the library pipeline's
///     identity and rollup columns (<c>IdentityKey</c> except through the re-key primitive, <c>NormalizedTitle</c>,
///     hierarchy and index columns, availability, counts, added dates, default version, duration, badges).
/// </summary>
internal static class CatalogMetadataWriter
{
    private static readonly JsonSerializerOptions TrailerJson = new(JsonSerializerDefaults.Web);

    /******************************************************************
     *  Plans
     ******************************************************************/

    /// <summary>
    ///     Writes <paramref name="plan"/>: re-validates the item (still there, same identity key, same state, not locked —
    ///     unless an administrator's action), re-keys it to its TMDB key (a collision merges it into the current holder),
    ///     then writes the root, its genres/keywords/credits and, for shows, its seasons and episodes.
    /// </summary>
    /// <param name="session"> The caller's gated session. </param>
    /// <param name="identity"> Re-key / merge primitives (Core variants: the caller holds the gate). </param>
    /// <param name="plan"> What was fetched. </param>
    /// <param name="options"> Refresh intervals. </param>
    /// <param name="ratingCountry"> The rating country in effect now (read under the gate, so a changed setting is honoured). </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    /// <returns> The surviving item id, or <see langword="null"/> when the item changed meanwhile and nothing was written. </returns>
    public static async Task<int?> ApplyAsync(CatalogWriteSession session, CatalogIdentityService identity, ItemPlan plan,
                                             CatalogMatchingOptions options, string ratingCountry, CancellationToken cancellationToken)
    {
        var db   = session.Db;
        var work = plan.Work;
        var item = await db.CatalogItems.FirstOrDefaultAsync(i => i.Id == work.ItemId, cancellationToken);
        if (item == null || item.IdentityKey != work.IdentityKey) return null;
        if (!work.Manual && (item.MatchState != work.State || (item.MatchLocked && plan.WriteRoot))) return null;

        var id = item.Id;
        if (plan.WriteRoot && item.IdentityKey != plan.NewKey)
        {
            var rekey = await identity.ReKeyCoreAsync(session, id, plan.NewKey, allowLocked: work.Manual, cancellationToken);
            if (!rekey.Succeeded) throw new InvalidOperationException($"Re-keying catalog item {id} to its TMDB key failed: {rekey.Error}.");
            id   = rekey.ItemId;
            item = await db.CatalogItems.FirstAsync(i => i.Id == id, cancellationToken);
            // Merged into a title an administrator locked: its manual metadata wins (the merge already gave the
            // re-parented seasons and episodes the survivor's rating).
            if (!work.Manual && item.MatchLocked) return id;
        }

        if (plan.WriteRoot)
        {
            WriteRoot(item, plan, session.Now, options, ratingCountry);
            await db.SaveChangesAsync(cancellationToken);
            await WriteGenresAsync(db, id, plan.Movie?.Genres ?? plan.Show!.Genres, cancellationToken);
            await WriteKeywordsAsync(db, id, plan.Movie?.Keywords ?? plan.Show!.Keywords, cancellationToken);
            await WriteCreditsAsync(db, id, plan.Movie?.Cast ?? plan.Show!.Cast, plan.Movie?.Crew ?? plan.Show!.Crew, plan.Profiles, cancellationToken);
            session.ChangedItems.Add(id);
        }
        if (item.Type == CatalogItemType.Show) await WriteChildrenAsync(session, item, plan, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return id;
    }

    private static void WriteRoot(CatalogItem item, ItemPlan plan, DateTime now, CatalogMatchingOptions options, string ratingCountry)
    {
        var movie = plan.Movie;
        var show  = plan.Show;
        SetTitle(item, movie?.Title ?? show!.Title);
        item.OriginalTitle    = Clamp(movie?.OriginalTitle ?? show?.OriginalTitle, 512);
        item.Tagline          = Clamp(movie?.Tagline ?? show?.Tagline, 1024);
        item.Overview         = Clamp(movie?.Overview ?? show?.Overview, 16384);
        item.Year             = movie?.Year ?? show?.Year ?? item.Year;
        item.ReleaseDate      = movie != null ? movie.ReleaseDate : show!.FirstAirDate;
        item.RuntimeMinutes   = movie != null ? movie.RuntimeMinutes : show!.EpisodeRuntimeMinutes;
        item.CommunityRating  = movie?.CommunityRating ?? show?.CommunityRating;
        item.CommunityRatingVotes = item.CommunityRating == null ? null : movie?.CommunityRatingVotes ?? show?.CommunityRatingVotes;
        item.LastAirDate      = show?.LastAirDate;
        item.Studio           = Clamp(movie?.Studio ?? show?.Studio, 256);
        item.Status           = show != null ? Clamp(show.Status, 64) : null;
        item.CollectionTmdbId = movie?.CollectionTmdbId;
        item.TmdbId           = plan.TmdbId;
        var external = movie?.ExternalIds ?? show!.ExternalIds;
        item.ImdbId           = Clamp(external.ImdbId, 32) ?? item.ImdbId;
        item.TvdbId           = external.TvdbId ?? item.TvdbId;
        item.TrailersJson     = TrailersJson(movie?.Trailers ?? show!.Trailers);
        var system = CertificationLadder.SystemFor(item.Type);
        item.CertificationsJson = CatalogRatings.Serialize(system, plan.Certifications);
        ApplyRating(item, CertificationLadder.Resolve(system, plan.Certifications, ratingCountry));
        item.MetadataLanguage = Clamp(plan.Language, 16);

        var hadBackdrop = item.BackdropKey != null;
        var hadPoster   = item.PosterKey != null;
        item.PosterKey   = Apply(plan.Poster, item.PosterKey);
        item.BackdropKey = Apply(plan.Backdrop, item.BackdropKey);
        item.LogoKey     = Apply(plan.Logo, item.LogoKey);
        // Colors come from the backdrop, else the poster — never the logo.
        item.ColorsJson = PickColors(item.ColorsJson, (plan.Backdrop, hadBackdrop), (plan.Poster, hadPoster));
        var meta = ArtworkMeta.Parse(item.ArtworkMetaJson);
        item.ArtworkMetaJson = (meta with
        {
            Poster   = plan.Poster.SizeOr(meta.Poster),
            Backdrop = plan.Backdrop.SizeOr(meta.Backdrop),
            Logo     = plan.Logo.SizeOr(meta.Logo),
            LogoTone = plan.Logo.Kind switch { ImageSlotKind.Set => plan.Logo.Tone, ImageSlotKind.Clear => null, _ => meta.LogoTone },
        }).ToJson();
        if (plan.Backdrops != null) item.BackdropsJson = ArtworkBackdrops.ToJson(plan.Backdrops);

        if (plan.Work.ForcedTmdbId != null)
        {
            item.MatchState  = MatchState.Manual;
            item.MatchLocked = true;
        }
        else if (item.MatchState != MatchState.Manual)
        {
            item.MatchState = MatchState.Matched;
        }
        item.MatchAttempts       = 0;
        item.MatchIssue          = MatchIssue.None;
        item.MatchNote           = null;
        item.MetadataRefreshedAt = now;
        // Spread around the interval (fixed per item), so titles matched together do not fall due together.
        item.NextMatchAttemptAt  = now + options.Jittered(show != null && CatalogMatcher.IsContinuing(show) ? options.ContinuingRefresh : options.SettledRefresh, item.Id);
        item.UpdatedAt           = now;
    }

    /******************************************************************
     *  Seasons & episodes
     ******************************************************************/

    private static async Task WriteChildrenAsync(CatalogWriteSession session, CatalogItem show, ItemPlan plan, CancellationToken cancellationToken)
    {
        var db = session.Db;
        var now = session.Now;
        var seasons  = await db.CatalogItems.Where(i => i.Type == CatalogItemType.Season && i.ParentId == show.Id).ToListAsync(cancellationToken);
        var episodes = await db.CatalogItems.Where(i => i.Type == CatalogItemType.Episode && i.GrandparentId == show.Id).ToListAsync(cancellationToken);

        foreach (var season in seasons)
        {
            if (season.Index is not { } number || !plan.Seasons.TryGetValue(number, out var data) || season.MatchLocked) continue;
            var name = data.Details?.Name ?? data.Summary?.Name;
            if (!string.IsNullOrWhiteSpace(name)) SetTitle(season, name);
            season.Overview    = Clamp(data.Details?.Overview ?? data.Summary?.Overview, 16384);
            season.ReleaseDate = data.Details?.AirDate ?? data.Summary?.AirDate;
            season.Year        = season.ReleaseDate?.Year;
            season.TmdbId      = data.Details?.TmdbId ?? data.Summary?.TmdbId;
            var hadPoster = season.PosterKey != null;
            season.PosterKey  = Apply(data.Poster, season.PosterKey);
            season.ColorsJson = PickColors(season.ColorsJson, (data.Poster, hadPoster));
            var seasonMeta = ArtworkMeta.Parse(season.ArtworkMetaJson);
            season.ArtworkMetaJson = (seasonMeta with { Poster = data.Poster.SizeOr(seasonMeta.Poster) }).ToJson();
            MarkMatched(season, now);
            session.ChangedItems.Add(season.Id);
        }

        foreach (var episode in episodes)
        {
            if (episode.MatchLocked) continue;
            var key = LocalEpisodeKey.Of(episode);
            if (plan.Episodes.TryGetValue(key, out var data))
            {
                var metadata = data.Metadata;
                // Only the display title: NormalizedTitle stays (it identifies unnumbered episodes).
                if (!string.IsNullOrWhiteSpace(metadata.Title)) SetTitle(episode, metadata.Title);
                episode.Overview        = Clamp(metadata.Overview, 16384);
                // A date-named file's date is its identity (season = year, number = MMDD): never replaced.
                if (!IsDateNumbered(episode.ParentIndex, episode.Index, episode.ReleaseDate))
                    episode.ReleaseDate = metadata.AirDate ?? episode.ReleaseDate;
                episode.Year            = episode.ReleaseDate?.Year;
                episode.RuntimeMinutes  = metadata.RuntimeMinutes;
                episode.CommunityRating = metadata.CommunityRating;
                episode.TmdbId          = metadata.TmdbId;
                var hadThumb = episode.ThumbKey != null;
                episode.ThumbKey   = Apply(data.Still, episode.ThumbKey);
                episode.ColorsJson = PickColors(episode.ColorsJson, (data.Still, hadThumb));
                var episodeMeta = ArtworkMeta.Parse(episode.ArtworkMetaJson);
                episode.ArtworkMetaJson = (episodeMeta with { Thumb = data.Still.SizeOr(episodeMeta.Thumb) }).ToJson();
                MarkMatched(episode, now);
                session.ChangedItems.Add(episode.Id);
            }
            else if (plan.AttemptedEpisodes.Contains(key) && episode.MatchState == MatchState.Unmatched)
            {
                // TMDB has no such episode (yet): keep the local title, retry with backoff.
                episode.MatchAttempts     += 1;
                episode.NextMatchAttemptAt = now + CatalogMatchingOptions.BackoffFor(episode.MatchAttempts);
                episode.MatchIssue         = MatchIssue.NotFound;
                episode.MatchNote          = episode.Index is { } number
                    ? $"No details are listed for season {episode.ParentIndex ?? 0}, episode {number} yet."
                    : $"No episode with this title is listed for season {episode.ParentIndex ?? 0} yet.";
            }
        }

        // Seasons and episodes carry the show's rating, whether or not the show row was written now.
        foreach (var child in seasons.Concat(episodes))
        {
            if (child.ContentRating == show.ContentRating && child.RatingCountry == show.RatingCountry
                && child.RatingSystem == show.RatingSystem && child.RatingRank == show.RatingRank) continue;
            child.ContentRating = show.ContentRating;
            child.RatingCountry = show.RatingCountry;
            child.RatingSystem  = show.RatingSystem;
            child.RatingRank    = show.RatingRank;
            child.UpdatedAt     = now;
            session.ChangedItems.Add(child.Id);
        }
    }

    /// <summary>
    ///     Whether an episode is identified by its air date (a date-named file becomes season = year, number =
    ///     month × 100 + day, with that date as <c>ReleaseDate</c>): it is looked up by air date and its date is kept.
    /// </summary>
    /// <param name="season"> <c>ParentIndex</c>. </param>
    /// <param name="number"> <c>Index</c>. </param>
    /// <param name="releaseDate"> <c>ReleaseDate</c>. </param>
    internal static bool IsDateNumbered(int? season, int? number, DateOnly? releaseDate)
        => releaseDate is { } date && season == date.Year && number == date.Month * 100 + date.Day;

    private static void MarkMatched(CatalogItem item, DateTime now)
    {
        if (item.MatchState != MatchState.Manual) item.MatchState = MatchState.Matched;
        item.MatchAttempts       = 0;
        item.NextMatchAttemptAt  = null;
        item.MatchIssue          = MatchIssue.None;
        item.MatchNote           = null;
        item.MetadataRefreshedAt = now;
        item.UpdatedAt           = now;
    }

    /******************************************************************
     *  Genres, keywords, people
     ******************************************************************/

    private static async Task WriteGenresAsync(MediaServerDbContext db, int itemId, IReadOnlyList<MetadataGenre> genres, CancellationToken cancellationToken)
    {
        var names = genres.Select(g => Clamp(g.Name, 128) ?? "").Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var rows = await db.Genres.Where(g => names.Contains(g.Name)).ToListAsync(cancellationToken);
        foreach (var name in names.Where(n => rows.All(g => g.Name != n)))
        {
            var genre = new Genre { Name = name };
            db.Genres.Add(genre);
            rows.Add(genre);
        }
        await db.SaveChangesAsync(cancellationToken);

        var wanted = rows.Select(g => g.Id).ToHashSet();
        var links = await db.ItemGenres.Where(l => l.CatalogItemId == itemId).ToListAsync(cancellationToken);
        db.ItemGenres.RemoveRange(links.Where(l => !wanted.Contains(l.GenreId)));
        foreach (var genreId in wanted.Where(g => links.All(l => l.GenreId != g)))
            db.ItemGenres.Add(new ItemGenre { GenreId = genreId, CatalogItemId = itemId });
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task WriteKeywordsAsync(MediaServerDbContext db, int itemId, IReadOnlyList<MetadataKeyword> keywords, CancellationToken cancellationToken)
    {
        var byId = keywords.Where(k => k.TmdbId > 0 && !string.IsNullOrWhiteSpace(k.Name)).DistinctBy(k => k.TmdbId).ToList();
        var ids = byId.Select(k => (int?)k.TmdbId).ToList();
        var rows = await db.Keywords.Where(k => ids.Contains(k.TmdbId)).ToListAsync(cancellationToken);
        foreach (var keyword in byId)
        {
            var name = Clamp(keyword.Name, 128)!;
            var row = rows.FirstOrDefault(k => k.TmdbId == keyword.TmdbId);
            if (row == null)
            {
                row = new Keyword { TmdbId = keyword.TmdbId, Name = name };
                db.Keywords.Add(row);
                rows.Add(row);
            }
            else if (row.Name != name)
            {
                row.Name = name;
            }
        }
        await db.SaveChangesAsync(cancellationToken);

        var wanted = rows.Select(k => k.Id).ToHashSet();
        var links = await db.ItemKeywords.Where(l => l.CatalogItemId == itemId).ToListAsync(cancellationToken);
        db.ItemKeywords.RemoveRange(links.Where(l => !wanted.Contains(l.KeywordId)));
        foreach (var keywordId in wanted.Where(k => links.All(l => l.KeywordId != k)))
            db.ItemKeywords.Add(new ItemKeyword { KeywordId = keywordId, CatalogItemId = itemId });
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    ///     Replaces the item's credits: the top <see cref="MetadataLimits.MaxCast"/> cast by billing order and the kept
    ///     crew jobs. People are shared by TMDB id; a prefetched profile picture is written, an existing one is never
    ///     cleared (another title may have fetched it).
    /// </summary>
    private static async Task WriteCreditsAsync(MediaServerDbContext db, int itemId, IReadOnlyList<MetadataCastMember> cast, IReadOnlyList<MetadataCrewMember> crew,
                                                IReadOnlyDictionary<int, ImageSlot> profiles, CancellationToken cancellationToken)
    {
        var castList = cast.OrderBy(c => c.Order).Take(MetadataLimits.MaxCast).ToList();
        var crewList = crew.Where(c => MetadataLimits.CrewJobs.Contains(c.Job)).OrderBy(c => c.Order).Take(MetadataLimits.MaxCrew).ToList();
        var names = new Dictionary<int, string>();
        foreach (var member in castList) names.TryAdd(member.PersonTmdbId, member.Name);
        foreach (var member in crewList) names.TryAdd(member.PersonTmdbId, member.Name);

        var ids = names.Keys.Select(id => (int?)id).ToList();
        var people = await db.People.Where(p => ids.Contains(p.TmdbId)).ToListAsync(cancellationToken);
        var byTmdb = people.ToDictionary(p => p.TmdbId!.Value);
        foreach (var (tmdbId, rawName) in names)
        {
            var name = Clamp(rawName, 256) ?? "Unknown";
            if (!byTmdb.TryGetValue(tmdbId, out var person))
            {
                person = new Person { TmdbId = tmdbId, Name = name };
                db.People.Add(person);
                byTmdb[tmdbId] = person;
            }
            else if (person.Name != name)
            {
                person.Name = name;
            }
            if (profiles.TryGetValue(tmdbId, out var profile) && profile.Kind == ImageSlotKind.Set) person.ProfileKey = profile.Key;
        }
        await db.SaveChangesAsync(cancellationToken);

        await db.Credits.Where(c => c.CatalogItemId == itemId).ExecuteDeleteAsync(cancellationToken);
        foreach (var member in castList)
            db.Credits.Add(new Credit
            {
                CatalogItemId = itemId, PersonId = byTmdb[member.PersonTmdbId].Id, Kind = CreditKind.Cast,
                Character = Clamp(member.Character, 512), Order = member.Order,
            });
        foreach (var member in crewList)
            db.Credits.Add(new Credit
            {
                CatalogItemId = itemId, PersonId = byTmdb[member.PersonTmdbId].Id, Kind = CreditKind.Crew,
                Job = Clamp(member.Job, 128), Order = member.Order,
            });
        await db.SaveChangesAsync(cancellationToken);
    }

    /******************************************************************
     *  Unsuccessful attempts
     ******************************************************************/

    /// <summary>
    ///     Records an unsuccessful attempt: the item keeps its state; <c>MatchAttempts</c> grows, the next attempt moves out
    ///     along <see cref="CatalogMatchingOptions.UnmatchedBackoff"/> and the reason is kept for the admin page. For new
    ///     episodes of a show, their own backoff moves instead. Nothing is written when the item changed meanwhile.
    /// </summary>
    /// <returns> <see langword="true"/> when the item was updated. </returns>
    public static async Task<bool> RecordNotMatchedAsync(CatalogWriteSession session, MatchWork work, MatchIssue issue, string note,
                                                         CancellationToken cancellationToken)
    {
        var db = session.Db;
        var now = session.Now;
        var clamped = Clamp(note, 512);
        if (work.Kind == MatchWorkKind.Episodes)
        {
            var retry = now + CatalogMatchingOptions.BackoffFor(2);
            return await PendingEpisodes(db, work, now).ExecuteUpdateAsync(u => u
                .SetProperty(i => i.MatchAttempts, i => i.MatchAttempts + 1)
                .SetProperty(i => i.NextMatchAttemptAt, (DateTime?)retry)
                .SetProperty(i => i.MatchIssue, issue)
                .SetProperty(i => i.MatchNote, clamped), cancellationToken) > 0;
        }

        var attempts = work.Attempts + 1;
        var next = now + CatalogMatchingOptions.BackoffFor(attempts);
        return await Unchanged(db, work).ExecuteUpdateAsync(u => u
            .SetProperty(i => i.MatchAttempts, attempts)
            .SetProperty(i => i.NextMatchAttemptAt, (DateTime?)next)
            .SetProperty(i => i.MatchIssue, issue)
            .SetProperty(i => i.MatchNote, clamped), cancellationToken) > 0;
    }

    /// <summary>
    ///     Records a transient provider failure: only the next attempt time moves (state, attempts and the recorded reason
    ///     stay; a transient failure is never the item's fault).
    /// </summary>
    public static async Task RecordTransientAsync(CatalogWriteSession session, MatchWork work, TimeSpan delay, CancellationToken cancellationToken)
    {
        var next = session.Now + delay;
        var query = work.Kind == MatchWorkKind.Episodes ? PendingEpisodes(session.Db, work, session.Now) : Unchanged(session.Db, work);
        await query.ExecuteUpdateAsync(u => u.SetProperty(i => i.NextMatchAttemptAt, (DateTime?)next), cancellationToken);
    }

    /// <summary> The work's item, provided it is still what the pass read (same key and state; unlocked unless an admin action). </summary>
    private static IQueryable<CatalogItem> Unchanged(MediaServerDbContext db, MatchWork work)
        => db.CatalogItems.Where(i => i.Id == work.ItemId && i.IdentityKey == work.IdentityKey && i.MatchState == work.State
                                      && (work.Manual || !i.MatchLocked));

    /// <summary> The show's unmatched, due episodes in the work's seasons. </summary>
    private static IQueryable<CatalogItem> PendingEpisodes(MediaServerDbContext db, MatchWork work, DateTime now)
    {
        var seasons = (work.Seasons ?? new HashSet<int>()).ToList();
        return db.CatalogItems.Where(i => i.Type == CatalogItemType.Episode && i.GrandparentId == work.ItemId && i.MatchState == MatchState.Unmatched
                                          && !i.MatchLocked && (i.NextMatchAttemptAt == null || i.NextMatchAttemptAt <= now)
                                          && seasons.Contains(i.ParentIndex ?? 0));
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static void SetTitle(CatalogItem item, string title)
    {
        var clean = Clamp(title.Trim(), 512)!;
        if (clean.Length == 0) return;
        item.Title = clean;
        var sort = TitleNormalizer.SortTitle(clean);
        item.SortTitle = sort.Length > 512 ? sort[..512] : sort;
    }

    private static void ApplyRating(CatalogItem item, ResolvedRating rating)
    {
        item.ContentRating = Clamp(rating.ContentRating, 32);
        item.RatingCountry = Clamp(rating.Country, 8);
        item.RatingSystem  = rating.System;
        item.RatingRank    = rating.Rank;
    }

    private static string? Apply(ImageSlot slot, string? current) => slot.Kind switch
    {
        ImageSlotKind.Set   => slot.Key,
        ImageSlotKind.Clear => null,
        _                   => current,
    };

    /// <summary>
    ///     <c>ColorsJson</c> from the first image in priority order: a newly written one gives its colors (when it has
    ///     any); one left unchanged keeps the current value; a cleared one passes to the next.
    /// </summary>
    private static string? PickColors(string? current, params (ImageSlot Slot, bool HadImage)[] sources)
    {
        foreach (var (slot, hadImage) in sources)
        {
            switch (slot.Kind)
            {
                case ImageSlotKind.Set when slot.ColorsJson != null: return slot.ColorsJson;
                case ImageSlotKind.Unchanged when hadImage: return current;
            }
        }
        return null;
    }

    /// <summary> The contract's trailer list (<c>[{name, site: "YouTube", key}]</c>), within the column's 8 KiB; <see langword="null"/> when none. </summary>
    internal static string? TrailersJson(IReadOnlyList<MetadataTrailer> trailers)
    {
        var list = trailers.Select(t => new { name = t.Name, site = t.Site, key = t.Key }).ToList();
        while (list.Count > 0)
        {
            var json = JsonSerializer.Serialize(list, TrailerJson);
            if (json.Length <= 8192) return json;
            list.RemoveAt(list.Count - 1);
        }
        return null;
    }

    private static string? Clamp(string? value, int max)
    {
        if (value == null) return null;
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return null;
        return trimmed.Length > max ? trimmed[..max] : trimmed;
    }
}
