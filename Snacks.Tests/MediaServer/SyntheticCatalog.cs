using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;

namespace Snacks.Tests.MediaServer;

/// <summary> Sizes of a <see cref="SyntheticCatalog"/>. </summary>
/// <param name="Movies"> Movies. </param>
/// <param name="Shows"> Shows. </param>
/// <param name="SeasonsPerShow"> Seasons per show (season numbers 1..n). </param>
/// <param name="EpisodesPerSeason"> Episodes per season. </param>
/// <param name="Albums"> Albums (one artist per four albums). </param>
/// <param name="TracksPerAlbum"> Tracks per album. </param>
internal sealed record SyntheticCatalogSpec(int Movies = 30, int Shows = 6, int SeasonsPerShow = 2, int EpisodesPerSeason = 3,
                                            int Albums = 4, int TracksPerAlbum = 3)
{
    /// <summary>
    ///     Also write browse metadata: genres, keywords, people and credits, artwork keys and colors, years,
    ///     community ratings, badges, durations, collections and default versions. On by default; the item rows and
    ///     their ranks/libraries are the same either way.
    /// </summary>
    public bool Metadata { get; init; } = true;

    /// <summary>
    ///     Episodes of one extra long-running show ("Long Running Show", TV-PG, Main library; seasons of 100), written after
    ///     the regular shows — the NextUp/Continue cost case. 0 = none.
    /// </summary>
    public int LongShowEpisodes { get; init; }

    /// <summary>
    ///     Share of movies additionally tagged with the first genre (a real library's "Drama"), so genre-based work (related
    ///     titles, genre rows and facets) meets a skewed distribution. 0 = the even spread only.
    /// </summary>
    public double DominantGenreShare { get; init; }

    /// <summary>
    ///     The browse-performance data set (≥ 10k movies, 300 × 5 × 10 episodes, 2k × 12 tracks), plus
    ///     a 1,000-episode show and a genre covering 40 % of the movies.
    /// </summary>
    public static SyntheticCatalogSpec Large { get; } = new(10_000, 300, 5, 10, 2_000, 12) { LongShowEpisodes = 1_000, DominantGenreShare = 0.4 };
}

/// <summary> One seeded item as the tests know it. </summary>
/// <param name="Id"> Item id. </param>
/// <param name="Type"> Item type. </param>
/// <param name="RatingRank"> Rank (<see langword="null"/> = unrated; music always null). </param>
/// <param name="Available"> Whether it has an available file. </param>
/// <param name="Libraries"> Libraries holding it (empty when unavailable). </param>
/// <param name="ParentId"> Parent item. </param>
/// <param name="GrandparentId"> Grandparent item. </param>
internal sealed record SyntheticItem(int Id, CatalogItemType Type, int? RatingRank, bool Available, int[] Libraries, int? ParentId, int? GrandparentId);

/// <summary>
///     A deterministic synthetic catalog written straight into a migrated <c>mediaserver.db</c> (prepared statements in one
///     transaction, so the large spec seeds in seconds). Titles are synthetic ("Movie 00001"). Layout:
///     <list type="bullet">
///         <item>libraries: <see cref="MainLibraryId"/> (video, every movie and show), <see cref="KidsLibraryId"/> (video, every
///               third movie and every third show as well), <see cref="MusicLibraryId"/> (music);</item>
///         <item>movie ranks cycle G 0, PG 8, PG-13 13, R 17, NC-17 18, unrated (half of those unmatched: system none);
///               show ranks cycle TV-Y 0, TV-Y7 7, TV-PG 10, TV-14 14, TV-MA 17, unrated; seasons and episodes carry their
///               show's rank (as the catalog keeps them);</item>
///         <item>every tenth movie is unavailable: an offline title — its file missing from disk, still a member of the main
///               library, no <see cref="CatalogItemLibrary"/> row (those exist only for available files);</item>
///         <item>every leaf has one <see cref="LibraryFile"/> linked through <see cref="CatalogItemFile"/>; music is never rated.</item>
///     </list>
/// </summary>
internal sealed class SyntheticCatalog
{
    public static readonly int?[] MovieRanks = [0, 8, 13, 17, 18, null];
    public static readonly int?[] TvRanks    = [0, 7, 10, 14, 17, null];

    public int MainLibraryId  { get; private set; }
    public int KidsLibraryId  { get; private set; }
    public int MusicLibraryId { get; private set; }

    public List<SyntheticItem> Items { get; } = new();

    /// <summary> Genre names by id (metadata on). </summary>
    public Dictionary<int, string> Genres { get; } = new();

    /// <summary> Genre names of each movie/show (metadata on). </summary>
    public Dictionary<int, List<string>> GenresOf { get; } = new();

    /// <summary> Year of each movie/show (metadata on). </summary>
    public Dictionary<int, int?> Years { get; } = new();

    /// <summary> Badge mask of each leaf (metadata on). </summary>
    public Dictionary<int, int> Badges { get; } = new();

    /// <summary> Person ids credited on each movie/show (metadata on). </summary>
    public Dictionary<int, List<int>> PeopleOf { get; } = new();

    /// <summary> Default file of each leaf. </summary>
    public Dictionary<int, int> FileOf { get; } = new();

    /// <summary> Movies with a backdrop and a logo (featured candidates). </summary>
    public HashSet<int> Featurable { get; } = new();

    /// <summary> The long-running show (<see cref="SyntheticCatalogSpec.LongShowEpisodes"/>), if seeded. </summary>
    public int? LongShowId { get; private set; }

    /// <summary> The synthetic artwork key of a (kind, item) pair: 64 lower-case hex. </summary>
    public static string Key(string kind, int id)
        => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(kind + ":" + id)));

    public IEnumerable<SyntheticItem> OfType(CatalogItemType type) => Items.Where(item => item.Type == type);

    public SyntheticItem this[int id] => Items.First(item => item.Id == id);

    /// <summary> Seeds <paramref name="spec"/> into the database behind <paramref name="db"/>. </summary>
    public static async Task<SyntheticCatalog> SeedAsync(MediaServerDbContext db, SyntheticCatalogSpec? spec = null)
    {
        spec ??= new SyntheticCatalogSpec();
        var catalog    = new SyntheticCatalog();
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var writer = new Writer(connection, transaction);

        catalog.MainLibraryId  = writer.Library("Movies & Shows", "video");
        catalog.KidsLibraryId  = writer.Library("Kids", "video");
        catalog.MusicLibraryId = writer.Library("Music", "music");

        var added = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // Metadata vocabularies: 12 genres, 240 keywords, 3000 people.
        var genreIds   = new List<int>();
        var keywordIds = new List<int>();
        var personIds  = new List<int>();
        if (spec.Metadata)
        {
            foreach (var name in GenreNames)
            {
                var id = writer.Genre(name);
                genreIds.Add(id);
                catalog.Genres[id] = name;
            }
            for (var k = 0; k < 240; k++) keywordIds.Add(writer.Keyword(9000 + k, $"keyword {k:D3}"));
            for (var p = 0; p < 3000; p++) personIds.Add(writer.Person(70_000 + p, $"Person {p:D4}", p % 4 == 0 ? Key("profile", p) : null));
        }

        void Describe(int id, int n, CatalogItemType type, int? collection = null)
        {
            if (!spec.Metadata) return;
            var year    = type == CatalogItemType.Movie ? (n % 13 == 0 ? (int?)null : 1950 + n % 75) : 1990 + n % 35;
            var rating  = n % 11 == 0 ? (double?)null : 1 + n % 90 / 10.0;
            var art     = n % 3 == 0;
            var badges  = (n % 7 == 0 ? (int)(CatalogBadges.FourK | CatalogBadges.Hdr10) : n % 5 == 0 ? (int)CatalogBadges.Sd : (int)CatalogBadges.Hd)
                          | (n % 4 == 0 ? (int)CatalogBadges.Surround51 : 0);
            writer.Describe(id, year, rating, Key("poster", id), art ? Key("backdrop", id) : null, art ? Key("logo", id) : null,
                            "{\"background\":\"#1d2d65\",\"accent\":\"#f08214\"}", badges,
                            type == CatalogItemType.Movie ? 5400 + n % 3600 : 2400, type == CatalogItemType.Movie ? 90 + n % 60 : 45, collection,
                            $"Overview of {type.ToString().ToLowerInvariant()} {n}.", $"Tagline {n}.");
            catalog.Years[id]  = year;
            catalog.Badges[id] = badges;
            if (art) catalog.Featurable.Add(id);

            var genres = new List<string>();
            for (var g = 0; g < 1 + n % 3; g++)
            {
                var genreId = genreIds[(n * 7 + g * 5) % genreIds.Count];
                if (genres.Contains(catalog.Genres[genreId])) continue;
                writer.ItemGenre(genreId, id);
                genres.Add(catalog.Genres[genreId]);
            }
            if (type == CatalogItemType.Movie && spec.DominantGenreShare > 0 && n % 100 < spec.DominantGenreShare * 100
                && !genres.Contains(catalog.Genres[genreIds[0]]))
            {
                writer.ItemGenre(genreIds[0], id);
                genres.Add(catalog.Genres[genreIds[0]]);
            }
            catalog.GenresOf[id] = genres;
            for (var k = 0; k < n % 6; k++) writer.ItemKeyword(keywordIds[(n * 13 + k * 31) % keywordIds.Count], id);

            var people = new List<int>();
            for (var c = 0; c < 5; c++)
            {
                var personId = personIds[(n * 17 + c * 101) % personIds.Count];
                if (people.Contains(personId)) continue;
                writer.Credit(id, personId, "cast", $"Character {c}", null, c);
                people.Add(personId);
            }
            // An "ensemble" actor in every fifth movie, so small catalogs have people credited across ratings.
            if (type == CatalogItemType.Movie && n % 5 == 0 && !people.Contains(personIds[0]))
            {
                writer.Credit(id, personIds[0], "cast", "Ensemble", null, 5);
                people.Add(personIds[0]);
            }
            var crewId = personIds[(n * 29 + 1500) % personIds.Count];
            writer.Credit(id, crewId, "crew", null, type == CatalogItemType.Show ? "Creator" : "Director", 0);
            people.Add(crewId);
            catalog.PeopleOf[id] = people;
        }

        for (var m = 0; m < spec.Movies; m++)
        {
            var rank      = MovieRanks[m % MovieRanks.Length];
            var system    = rank == null && m % 12 == 5 ? "none" : "movie";
            var available = m % 10 != 9;
            int[] libraries = !available ? [] : m % 3 == 0 ? [catalog.MainLibraryId, catalog.KidsLibraryId] : [catalog.MainLibraryId];
            var id = writer.Item("movie", null, null, null, null, $"Movie {m:D5}", system, rank, available, 1, added.AddMinutes(m));
            // An unavailable movie is an offline title: its file is missing from disk but still in its library (a title
            // no library holds any more — its library deleted — leaves browse and search; one on an offline share stays, greyed).
            catalog.FileOf[id] = writer.Leaf(id, $"/media/movies/Movie {m:D5}.mkv", available, available ? libraries : [catalog.MainLibraryId], "video",
                                             spec.Metadata ? 5400 + m % 3600 : 3600);
            writer.Memberships(id, libraries);
            Describe(id, m, CatalogItemType.Movie, m % 40 < 3 ? 500 + m / 40 : null);
            catalog.Items.Add(new SyntheticItem(id, CatalogItemType.Movie, rank, available, libraries, null, null));
        }

        for (var s = 0; s < spec.Shows; s++)
        {
            var rank = TvRanks[s % TvRanks.Length];
            int[] libraries = s % 3 == 0 ? [catalog.MainLibraryId, catalog.KidsLibraryId] : [catalog.MainLibraryId];
            var leafCount = spec.SeasonsPerShow * spec.EpisodesPerSeason;
            var showId = writer.Item("show", null, null, null, null, $"Show {s:D4}", "tv", rank, true, leafCount, added.AddMinutes(s));
            writer.Memberships(showId, libraries);
            Describe(showId, s, CatalogItemType.Show);
            catalog.Items.Add(new SyntheticItem(showId, CatalogItemType.Show, rank, true, libraries, null, null));
            for (var season = 1; season <= spec.SeasonsPerShow; season++)
            {
                var seasonId = writer.Item("season", showId, null, season, null, $"Season {season}", "tv", rank, true, spec.EpisodesPerSeason, added.AddMinutes(s));
                writer.Memberships(seasonId, libraries);
                catalog.Items.Add(new SyntheticItem(seasonId, CatalogItemType.Season, rank, true, libraries, showId, null));
                for (var episode = 1; episode <= spec.EpisodesPerSeason; episode++)
                {
                    var episodeId = writer.Item("episode", seasonId, showId, episode, season, $"Episode {episode}", "tv", rank, true, 1,
                                                added.AddMinutes(s).AddSeconds(season * 100 + episode));
                    catalog.FileOf[episodeId] = writer.Leaf(episodeId, $"/media/shows/Show {s:D4}/Season {season:D2}/S{season:D2}E{episode:D2}.mkv", true,
                                                            libraries, "video", 2400);
                    writer.Memberships(episodeId, libraries);
                    catalog.Items.Add(new SyntheticItem(episodeId, CatalogItemType.Episode, rank, true, libraries, seasonId, showId));
                }
            }
        }

        if (spec.LongShowEpisodes > 0)
        {
            int[] libraries = [catalog.MainLibraryId];
            var seasons = (spec.LongShowEpisodes + 99) / 100;
            var showId  = writer.Item("show", null, null, null, null, "Long Running Show", "tv", 10, true, spec.LongShowEpisodes, added);
            writer.Memberships(showId, libraries);
            Describe(showId, spec.Shows, CatalogItemType.Show);
            catalog.Items.Add(new SyntheticItem(showId, CatalogItemType.Show, 10, true, libraries, null, null));
            catalog.LongShowId = showId;
            for (var season = 1; season <= seasons; season++)
            {
                var count    = Math.Min(100, spec.LongShowEpisodes - (season - 1) * 100);
                var seasonId = writer.Item("season", showId, null, season, null, $"Season {season}", "tv", 10, true, count, added);
                writer.Memberships(seasonId, libraries);
                catalog.Items.Add(new SyntheticItem(seasonId, CatalogItemType.Season, 10, true, libraries, showId, null));
                for (var episode = 1; episode <= count; episode++)
                {
                    var episodeId = writer.Item("episode", seasonId, showId, episode, season, $"Episode {episode}", "tv", 10, true, 1,
                                                added.AddSeconds(season * 1000 + episode));
                    catalog.FileOf[episodeId] = writer.Leaf(episodeId, $"/media/shows/Long Running Show/Season {season:D2}/S{season:D2}E{episode:D3}.mkv", true,
                                                            libraries, "video", 2400);
                    writer.Memberships(episodeId, libraries);
                    catalog.Items.Add(new SyntheticItem(episodeId, CatalogItemType.Episode, 10, true, libraries, seasonId, showId));
                }
            }
        }

        var music  = new[] { catalog.MusicLibraryId };
        var artist = 0;
        for (var a = 0; a < spec.Albums; a++)
        {
            if (a % 4 == 0)
            {
                artist = writer.Item("artist", null, null, null, null, $"Artist {a / 4:D4}", "none", null, true, 0, added);
                writer.Memberships(artist, music);
                if (spec.Metadata) writer.Cover(artist, Key("cover", a));
                catalog.Items.Add(new SyntheticItem(artist, CatalogItemType.Artist, null, true, music, null, null));
            }
            var albumId = writer.Item("album", artist, null, null, null, $"Album {a:D4}", "none", null, true, spec.TracksPerAlbum, added.AddMinutes(a));
            writer.Memberships(albumId, music);
            if (spec.Metadata) writer.Cover(albumId, Key("cover", a));
            catalog.Items.Add(new SyntheticItem(albumId, CatalogItemType.Album, null, true, music, artist, null));
            for (var t = 1; t <= spec.TracksPerAlbum; t++)
            {
                var trackId = writer.Item("track", albumId, artist, t, 1, $"Track {t:D2}", "none", null, true, 1, added.AddMinutes(a));
                catalog.FileOf[trackId] = writer.Leaf(trackId, $"/media/music/Album {a:D4}/{t:D2}.flac", true, music, "audio", 200 + t);
                writer.Memberships(trackId, music);
                catalog.Items.Add(new SyntheticItem(trackId, CatalogItemType.Track, null, true, music, albumId, artist));
            }
        }

        await transaction.CommitAsync();
        return catalog;
    }

    /// <summary> The synthetic genre vocabulary. </summary>
    public static readonly string[] GenreNames =
        ["Action", "Adventure", "Animation", "Comedy", "Crime", "Documentary", "Drama", "Family", "Fantasy", "Horror", "Mystery", "Science Fiction"];

    /// <summary> Prepared inserts (EF's SQLite text format for times, lower-case enum names). </summary>
    private sealed class Writer
    {
        private readonly DbConnection  _connection;
        private readonly DbTransaction _transaction;
        private readonly DbCommand     _item, _file, _link, _member, _membership, _describe, _default, _itemGenre, _itemKeyword, _credit;
        private int _nextFile;

        public Writer(DbConnection connection, DbTransaction transaction)
        {
            _connection  = connection;
            _transaction = transaction;
            _item = Prepare("""
                INSERT INTO "CatalogItems" ("Type","ParentId","GrandparentId","Index","ParentIndex","Title","SortTitle","NormalizedTitle",
                    "RatingSystem","RatingRank","ContentRating","MatchState","MatchLocked","MatchAttempts","MatchIssue","IsAvailable","LeafCount",
                    "BadgesMask","AddedAt","UpdatedAt","LastLeafAddedAt")
                VALUES ($type,$parent,$grandparent,$index,$parentIndex,$title,$sort,$normalized,$system,$rank,$rating,'matched',0,0,'none',
                    $available,$leafs,0,$added,$added,$added) RETURNING "Id"
                """, "$type", "$parent", "$grandparent", "$index", "$parentIndex", "$title", "$sort", "$normalized", "$system", "$rank", "$rating",
                "$available", "$leafs", "$added");
            _file = Prepare("""
                INSERT INTO "LibraryFiles" ("Path","PathKey","Directory","FileName","Size","Mtime","Kind","HdrFormat","AddedAt","ProbeAttempts",
                    "SidecarSignature","IsExternalOutput","IsStackedPart","MissingSince","DurationSeconds","Container")
                VALUES ($path,$path,$directory,$name,1000,0,$kind,'none',$added,0,0,0,0,$missing,$duration,$container) RETURNING "Id"
                """, "$path", "$directory", "$name", "$kind", "$added", "$missing", "$duration", "$container");
            _default = Prepare("""UPDATE "CatalogItems" SET "DefaultFileId" = $file, "DurationSeconds" = $duration WHERE "Id" = $item""",
                               "$file", "$duration", "$item");
            _describe = Prepare("""
                UPDATE "CatalogItems" SET "Year" = $year, "CommunityRating" = $rating, "PosterKey" = $poster, "BackdropKey" = $backdrop,
                    "LogoKey" = $logo, "ColorsJson" = $colors, "BadgesMask" = $badges, "RuntimeMinutes" = $runtime,
                    "CollectionTmdbId" = $collection, "Overview" = $overview, "Tagline" = $tagline
                WHERE "Id" = $item
                """, "$year", "$rating", "$poster", "$backdrop", "$logo", "$colors", "$badges", "$runtime", "$collection", "$overview", "$tagline", "$item");
            _itemGenre   = Prepare("""INSERT INTO "ItemGenres" ("GenreId","CatalogItemId") VALUES ($genre,$item)""", "$genre", "$item");
            _itemKeyword = Prepare("""INSERT INTO "ItemKeywords" ("KeywordId","CatalogItemId") VALUES ($keyword,$item)""", "$keyword", "$item");
            _credit      = Prepare("""
                INSERT INTO "Credits" ("CatalogItemId","PersonId","Kind","Character","Job","Order")
                VALUES ($item,$person,$kind,$character,$job,$order)
                """, "$item", "$person", "$kind", "$character", "$job", "$order");
            _link       = Prepare("""INSERT INTO "CatalogItemFiles" ("CatalogItemId","LibraryFileId") VALUES ($item,$file)""", "$item", "$file");
            _member     = Prepare("""INSERT INTO "LibraryFileMembers" ("LibraryId","LibraryFileId") VALUES ($library,$file)""", "$library", "$file");
            _membership = Prepare("""INSERT INTO "CatalogItemLibraries" ("LibraryId","CatalogItemId") VALUES ($library,$item)""", "$library", "$item");
        }

        public int Library(string name, string kind)
        {
            using var command = _connection.CreateCommand();
            command.Transaction = _transaction;
            command.CommandText = """
                INSERT INTO "Libraries" ("Name","Kind","FoldersJson","ScanIntervalMinutes","TrickplayEnabled","CreatedAt","Revision")
                VALUES ($name,$kind,'[]',0,0,'2025-01-01 00:00:00',1) RETURNING "Id"
                """;
            Add(command, "$name", name);
            Add(command, "$kind", kind);
            return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        public int Item(string type, int? parent, int? grandparent, int? index, int? parentIndex, string title, string system, int? rank,
                        bool available, int leafs, DateTime added)
        {
            Set(_item, "$type", type);
            Set(_item, "$parent", parent);
            Set(_item, "$grandparent", grandparent);
            Set(_item, "$index", index);
            Set(_item, "$parentIndex", parentIndex);
            Set(_item, "$title", title);
            Set(_item, "$sort", title.ToLowerInvariant());
            Set(_item, "$normalized", title.ToLowerInvariant());
            Set(_item, "$system", system);
            Set(_item, "$rank", rank);
            Set(_item, "$rating", Label(system, rank));
            Set(_item, "$available", available ? 1 : 0);
            Set(_item, "$leafs", leafs);
            Set(_item, "$added", added.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture));
            return Convert.ToInt32(_item.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        private static string? Label(string system, int? rank) => (system, rank) switch
        {
            ("movie", 0) => "G", ("movie", 8) => "PG", ("movie", 13) => "PG-13", ("movie", 17) => "R", ("movie", 18) => "NC-17",
            ("tv", 0) => "TV-Y", ("tv", 7) => "TV-Y7", ("tv", 10) => "TV-PG", ("tv", 14) => "TV-14", ("tv", 17) => "TV-MA",
            _ => null,
        };

        public int Leaf(int itemId, string path, bool available, int[] libraries, string kind, double duration = 3600)
        {
            Set(_file, "$path", path + "#" + _nextFile++);
            Set(_file, "$directory", Path.GetDirectoryName(path) ?? "/");
            Set(_file, "$name", Path.GetFileName(path));
            Set(_file, "$kind", kind);
            Set(_file, "$added", "2025-01-01 00:00:00");
            Set(_file, "$missing", available ? null : "2025-02-01 00:00:00");
            Set(_file, "$duration", duration);
            Set(_file, "$container", kind == "audio" ? "flac" : "matroska");
            var fileId = Convert.ToInt32(_file.ExecuteScalar(), CultureInfo.InvariantCulture);
            Set(_link, "$item", itemId);
            Set(_link, "$file", fileId);
            _link.ExecuteNonQuery();
            foreach (var library in libraries)
            {
                Set(_member, "$library", library);
                Set(_member, "$file", fileId);
                _member.ExecuteNonQuery();
            }
            Set(_default, "$file", available ? fileId : null);
            Set(_default, "$duration", duration);
            Set(_default, "$item", itemId);
            _default.ExecuteNonQuery();
            return fileId;
        }

        public int Genre(string name) => Insert("""INSERT INTO "Genres" ("Name") VALUES ($name) RETURNING "Id" """, ("$name", name));

        public int Keyword(int tmdbId, string name)
            => Insert("""INSERT INTO "Keywords" ("TmdbId","Name") VALUES ($tmdb,$name) RETURNING "Id" """, ("$tmdb", tmdbId), ("$name", name));

        public int Person(int tmdbId, string name, string? profileKey)
            => Insert("""INSERT INTO "People" ("TmdbId","Name","ProfileKey") VALUES ($tmdb,$name,$profile) RETURNING "Id" """,
                      ("$tmdb", tmdbId), ("$name", name), ("$profile", profileKey));

        public void Describe(int itemId, int? year, double? rating, string poster, string? backdrop, string? logo, string colors, int badges,
                             double duration, int runtime, int? collection, string overview, string tagline)
        {
            Set(_describe, "$year", year);
            Set(_describe, "$rating", rating);
            Set(_describe, "$poster", poster);
            Set(_describe, "$backdrop", backdrop);
            Set(_describe, "$logo", logo);
            Set(_describe, "$colors", colors);
            Set(_describe, "$badges", badges);
            Set(_describe, "$runtime", runtime);
            Set(_describe, "$collection", collection);
            Set(_describe, "$overview", overview);
            Set(_describe, "$tagline", tagline);
            Set(_describe, "$item", itemId);
            _describe.ExecuteNonQuery();
        }

        public void Cover(int itemId, string key)
        {
            using var command = _connection.CreateCommand();
            command.Transaction = _transaction;
            command.CommandText = """UPDATE "CatalogItems" SET "PosterKey" = $key, "ThumbKey" = $key WHERE "Id" = $item""";
            Add(command, "$key", key);
            Add(command, "$item", itemId);
            command.ExecuteNonQuery();
        }

        public void ItemGenre(int genreId, int itemId)
        {
            Set(_itemGenre, "$genre", genreId);
            Set(_itemGenre, "$item", itemId);
            _itemGenre.ExecuteNonQuery();
        }

        public void ItemKeyword(int keywordId, int itemId)
        {
            Set(_itemKeyword, "$keyword", keywordId);
            Set(_itemKeyword, "$item", itemId);
            _itemKeyword.ExecuteNonQuery();
        }

        public void Credit(int itemId, int personId, string kind, string? character, string? job, int order)
        {
            Set(_credit, "$item", itemId);
            Set(_credit, "$person", personId);
            Set(_credit, "$kind", kind);
            Set(_credit, "$character", character);
            Set(_credit, "$job", job);
            Set(_credit, "$order", order);
            _credit.ExecuteNonQuery();
        }

        private int Insert(string sql, params (string Name, object? Value)[] parameters)
        {
            using var command = _connection.CreateCommand();
            command.Transaction = _transaction;
            command.CommandText = sql;
            foreach (var (name, value) in parameters) Add(command, name, value);
            return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        public void Memberships(int itemId, int[] libraries)
        {
            foreach (var library in libraries)
            {
                Set(_membership, "$library", library);
                Set(_membership, "$item", itemId);
                _membership.ExecuteNonQuery();
            }
        }

        private DbCommand Prepare(string sql, params string[] parameters)
        {
            var command = _connection.CreateCommand();
            command.Transaction = _transaction;
            command.CommandText = sql;
            foreach (var name in parameters) Add(command, name, null);
            command.Prepare();
            return command;
        }

        private static void Add(DbCommand command, string name, object? value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value         = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }

        private static void Set(DbCommand command, string name, object? value) => command.Parameters[name].Value = value ?? DBNull.Value;
    }
}
