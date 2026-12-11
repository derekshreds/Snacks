package com.snacks.player.tv

import kotlinx.serialization.json.jsonObject
import com.snacks.player.tv.api.Artwork
import com.snacks.player.tv.api.ArtworkColors
import com.snacks.player.tv.api.CastMember
import com.snacks.player.tv.api.CrewMember
import com.snacks.player.tv.api.EpisodeRef
import com.snacks.player.tv.api.HomePage
import com.snacks.player.tv.api.HomeRow
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.ItemRef
import com.snacks.player.tv.api.Markers
import com.snacks.player.tv.api.Person
import com.snacks.player.tv.api.PersonPage
import com.snacks.player.tv.api.PlayTarget
import com.snacks.player.tv.api.PlaybackSession
import com.snacks.player.tv.api.SessionAudioTrack
import com.snacks.player.tv.api.SessionSubtitleTrack
import com.snacks.player.tv.api.SessionVariant
import com.snacks.player.tv.api.SnacksJson
import com.snacks.player.tv.api.Trailer
import com.snacks.player.tv.api.UserState
import com.snacks.player.tv.api.Version
import kotlinx.serialization.KSerializer
import okhttp3.mockwebserver.MockResponse
import okio.Buffer
import java.net.URLDecoder
import java.util.concurrent.atomic.AtomicInteger

/**
 * A library on [FakeSnacks] that answers as the server does, full of what a real library can hold and the screens must
 * survive: empty rows and lists, missing and broken pictures, null and blank fields, very long titles, zero-length media,
 * a show with no episodes, an album with no tracks, an artist with no albums, a duplicated card and row, a colour that is
 * not one, title pages that answer 500, nothing, or not JSON, and a player whose streams and trickplay are broken.
 */
class AwkwardLibrary(
    /** The album's first track's title (a title that wraps on Now Playing, when a test sets it). */
    private val openingTitle: String = "Opening",
) {

    val longTitle = "The " + "Extraordinarily ".repeat(24) + "Long Title"

    private val sessions = AtomicInteger()

    /** The profile's My List (titles by id), as the server keeps it: PUT state changes it, the My List grid lists it. */
    val myList: MutableSet<Int> = java.util.concurrent.ConcurrentHashMap.newKeySet<Int>().apply { addAll(listOf(1, 20, 2)) }

    /** Where a playback that ended left each title (seconds), as the server keeps it: a season lists its episodes with it. */
    val playedTo: MutableMap<Int, Double> = java.util.concurrent.ConcurrentHashMap()
    private val sessionItems = java.util.concurrent.ConcurrentHashMap<String, Int>()

    /** Severance as [showStart] has it: not begun, then its next episode the one played (where it was left). */
    private fun begun(title: Item): Item {
        val playedOne = seasonOneItem.episodes.firstOrNull { playedTo.containsKey(it.id) }
        val next = when {
            playedOne != null -> EpisodeRef(playedOne.id, playedOne.title, 1, playedOne.index, playedOne.durationSeconds, UserState(positionSeconds = playedTo.getValue(playedOne.id)))
            showStart == "first" -> seasonOneItem.episodes.first().let { EpisodeRef(it.id, it.title, 1, it.index, it.durationSeconds, UserState()) }
            else -> null
        }
        // ("watched": every episode watched, nothing next, until one is played again.)
        val watched = if (showStart == "watched" && playedOne == null) title.userState.leafCount ?: 0 else 0
        return title.copy(nextEpisode = next, playTarget = null, userState = title.userState.copy(watchedLeafCount = watched))
    }

    /** Severance's numbered episodes in order (season, episode): what its NextUp walks. */
    private fun severanceOrder(): List<Item> =
        seasonOneItem.episodes.filter { it.index != null } + (if (longSeasonOne) moreOfSeasonOne else emptyList()) + seasonTwoItem.episodes

    private fun severanceEpisodeIds(): Set<Int> = (seasonOneItem.episodes + moreOfSeasonOne + seasonTwoItem.episodes).map { it.id }.toSet()

    /**
     * Severance's next episode by the server's NextUp rule (NextUpResolver): an episode under way wins; else the first not
     * watched after the last one watched (here the last in order stands for the most recent); none left: null.
     */
    private fun severanceNext(): EpisodeRef? {
        val states = severanceOrder().map { played(watchedAsKept(it)) }
        fun ref(episode: Item) = EpisodeRef(episode.id, episode.title, episode.parentIndex, episode.index, episode.durationSeconds, episode.userState)
        states.firstOrNull { it.userState.positionSeconds > 0 && !it.userState.completed }?.let { return ref(it) }
        val anchor = states.indexOfLast { it.userState.completed }
        return states.drop(anchor + 1).firstOrNull { !it.userState.completed }?.let(::ref)
    }

    private fun played(item: Item): Item = playedTo[item.id]?.let { at -> item.copy(userState = item.userState.copy(positionSeconds = at, completed = false)) } ?: item

    private fun listed(item: Item): Item {
        val kept = watchedAsKept(item).let { title -> if (carryVersions > 0 && title.id in 24..29) title.copy(versions = carriedVersions(title.id)) else title }
        return if (kept.type == "movie" || kept.type == "show") kept.copy(userState = kept.userState.copy(inMyList = kept.id in myList)) else kept
    }

    /** A title, or one of its seasons, marked or unmarked watched here: as the server now keeps it. */
    private fun watchedAsKept(item: Item): Item {
        fun kept(of: Item) = if (of.id in watchWritten) of.copy(userState = of.userState.copy(completed = of.id in watched)) else of
        return kept(item).let { title -> if (title.seasons.any { it.id in watchWritten }) title.copy(seasons = title.seasons.map(::kept)) else title }
    }

    private fun art(kind: Char, id: Int) = "${API}artwork/$kind$id"

    private val severance = ItemRef(20, "show", "Severance", artwork = Artwork(backdrop = art('b', 20), logo = art('l', 20)))
    private val seasonOne = ItemRef(21, "season", "Season 1", index = 1)
    private val band = ItemRef(50, "artist", "The Band", artwork = Artwork(poster = art('p', 50)))
    private val firstAlbum = ItemRef(40, "album", "First Album", artwork = Artwork(poster = art('x', 40)))

    private val cast = listOf(
        CastMember(301, "Britt Lower", "Helly R.", art('p', 301)),
        CastMember(302, "", null, null),
        CastMember(303, longTitle, longTitle, art('x', 303)),
        CastMember(0, "No Id", "Nobody", null),
    )
    private val crew = listOf(CrewMember(304, "Ben Stiller", "Director"), CrewMember(0, "", ""))

    private fun film(id: Int, title: String = "Film $id") = Item(
        id = id, type = "movie", title = title, year = 1990 + id % 35, runtimeMinutes = 90 + id % 60, durationSeconds = (90 + id % 60) * 60.0,
        artwork = Artwork(poster = if (id % 4 == 0) null else art('p', id), backdrop = if (id % 3 == 0) null else art('b', id)),
        communityRating = if (id % 5 == 0) null else 5.0 + id % 50 / 10.0, overview = if (id % 2 == 0) null else "A film.",
    )

    private fun season(id: Int, index: Int?, title: String) = Item(id = id, type = "season", title = title, index = index, parent = severance)

    private fun episode(id: Int, index: Int?, title: String, seconds: Double?, at: Double = 0.0) = Item(
        id = id, type = "episode", title = title, index = index, parentIndex = 1, durationSeconds = seconds,
        grandparent = severance, parent = seasonOne, show = severance, season = seasonOne,
        artwork = Artwork(thumb = if (id % 2 == 0) art('p', id) else art('x', id)),
        userState = UserState(positionSeconds = at, durationSeconds = seconds),
    )

    private fun track(id: Int, index: Int?, title: String, seconds: Double?) = Item(
        id = id, type = "track", title = title, index = index, parentIndex = 1, durationSeconds = seconds, album = firstAlbum, artist = band,
        artistName = "The Band",
    )

    private val dune = Item(
        id = 1, type = "movie", title = "Dune: Part Two", year = 2024, contentRating = "PG-13", runtimeMinutes = 166, durationSeconds = 9960.0,
        genres = listOf("Science Fiction", "Adventure"), communityRating = 8.2,
        artwork = Artwork(poster = art('p', 1), backdrop = art('b', 1), logo = art('l', 1), backdropTextless = art('x', 1), colors = ArtworkColors("#1a1410", "not a colour")),
        badges = listOf("4K", "HDR", "Atmos"),
        userState = UserState(positionSeconds = 124.0, durationSeconds = 9960.0, inMyList = true),
        overview = "Paul Atreides unites with the Fremen.", tagline = "Long live the fighters.", releaseDate = "2024-03-01",
        playTarget = PlayTarget(1, "Resume", 124.0, 9960.0), versions = listOf(Version(11, "4K HDR"), Version(12, "1080p"), Version(13, "", playable = false)),
        cast = cast, crew = crew, studio = "Legendary", status = "Released",
        trailers = listOf(Trailer("Official Trailer", "YouTube", "Way9Dexny3w"), Trailer("", "", "")),
        related = listOf(film(1001), Item(id = 2, type = "movie", title = longTitle), Item(id = 3, type = "movie", title = "Zero Length"), Item(id = 5, type = "movie", title = "Broken page")),
    )

    private val long = Item(
        id = 2, type = "movie", title = longTitle, contentRating = "UNRATED-".repeat(8), genres = (1..30).map { "Genre $it" },
        badges = listOf("", "4K", "HDR10+", "Dolby Vision", "Dolby Atmos", "DTS:X", "IMAX"), overview = "Words ".repeat(500), tagline = longTitle,
        cast = (1..60).map { CastMember(400 + it, "Person $it " + "Name".repeat(it % 5), if (it % 2 == 0) longTitle else null, null) },
        crew = (1..20).map { CrewMember(500 + it, "Crew $it", "Job $it") },
        related = (1001..1030).map { film(it) }, communityRating = 10.0, releaseDate = "not a date", runtimeMinutes = 9999, durationSeconds = 599_940.0,
        evidenceFrom = "home",
    )

    private val zero = Item(
        id = 3, type = "movie", title = "Zero Length", durationSeconds = 0.0, runtimeMinutes = 0,
        artwork = Artwork(poster = art('x', 3), backdrop = art('e', 3), logo = art('e', 3)),
        userState = UserState(positionSeconds = 50.0, durationSeconds = 0.0, completed = true),
        playTarget = PlayTarget(3, "Resume", 50.0, 0.0), remainingSeconds = -50.0,
    )

    private val unavailable = Item(id = 4, type = "movie", title = "Not Available", available = false, versions = listOf(Version(41, "Missing file", playable = false)), playTarget = PlayTarget(4))

    private val show = Item(
        id = 20, type = "show", title = "Severance", year = 2022, contentRating = "TV-MA", genres = listOf("Drama", "Mystery"),
        artwork = Artwork(poster = art('p', 20), backdrop = art('b', 20), logo = art('l', 20)),
        userState = UserState(leafCount = 19, watchedLeafCount = 3, newLeafCount = 0),
        overview = "Mark leads a team of office workers.", playTarget = PlayTarget(26, "Resume S1:E2", 48.6, 3240.0),
        nextEpisode = EpisodeRef(26, "Half Loop", 1, 2, 3240.0, UserState(positionSeconds = 48.6)),
        seasonCount = 3, seasons = listOf(season(21, 1, "Season 1"), season(22, 2, "Season 2"), season(23, 0, "Specials")),
        cast = cast, crew = crew, related = listOf(film(1002), Item(id = 30, type = "show", title = "Empty Show")), trailers = listOf(Trailer("Teaser", "Vimeo", "123")),
    )
    private val seasonOneItem = Item(
        id = 21, type = "season", title = "Season 1", index = 1, parent = severance,
        episodes = listOf(episode(24, 1, "Good News About Hell", 3300.0), episode(25, null, longTitle, 0.0), episode(26, 2, "Half Loop", 3240.0, at = 48.6)),
    )
    private val seasonTwoItem = season(22, 2, "Season 2").copy(
        episodes = listOf(episode(28, 1, "Second Start", 3000.0).copy(parentIndex = 2), episode(29, 2, "Second Middle", 3100.0).copy(parentIndex = 2)),
    )
    /** Season one running on past Half Loop (episodes 60 to 69, E3 to E12), when a test sets [longSeasonOne]. */
    private val moreOfSeasonOne = (60..69).map { episode(it, it - 57, "Later Episode ${it - 57}", 3000.0) }

    /** Season one ten episodes longer ([moreOfSeasonOne]): an episode far down its show's page. */
    @Volatile var longSeasonOne = false
    private val emptyShow = Item(id = 30, type = "show", title = "Empty Show", seasonCount = 0)
    private val oddShow = Item(
        id = 31, type = "show", title = "Odd Seasons", seasons = listOf(Item(id = 32, type = "season", title = ""), Item(id = 33, type = "season", title = "Season 9", index = 9)),
        nextEpisode = EpisodeRef(34, "", parentIndex = 7),
    )
    private val oddSeason = Item(id = 32, type = "season", title = "", episodes = listOf(Item(id = 35, type = "episode", title = "", durationSeconds = 0.0), Item(id = 36, type = "episode", title = "No length")))

    private val album = Item(
        id = 40, type = "album", title = "First Album", year = 2001, artistName = "The Band", artist = band, artwork = Artwork(poster = art('x', 40)),
        tracks = listOf(track(41, 1, openingTitle, 215.0), track(42, 2, "", 0.0), track(43, null, longTitle, 3600.0 * 3), track(44, 4, "Last", 1.0)),
        totalDurationSeconds = 15_000.0, genres = listOf("Rock"),
    )
    private val emptyAlbum = Item(id = 46, type = "album", title = "Empty Album")
    private val silentAlbum = Item(
        id = 47, type = "album", title = longTitle, artwork = Artwork(poster = art('e', 47)),
        tracks = listOf(Item(id = 48, type = "track", title = "Silence", durationSeconds = 0.0), Item(id = 49, type = "track", title = "", durationSeconds = null)),
    )
    private val artist: Item get() = Item(
        id = 50, type = "artist", title = "The Band", artwork = Artwork(poster = art(bandPicture, 50), backdrop = art('b', 50)),
        albums = listOf(album, emptyAlbum, silentAlbum), topTracks = listOf(track(41, 1, openingTitle, 215.0), track(43, null, longTitle, 3600.0 * 3)),
        appearsOn = listOf(silentAlbum), overview = "Words ".repeat(300),
    )

    /** The Band's picture: `p` a real one, `b` missing, `x` not a picture, `e` an empty answer ([picture]). */
    @Volatile var bandPicture = 'p'
    private val lonelyArtist = Item(id = 51, type = "artist", title = "Nobody's Band")

    /** An artist with no picture and four albums, the first's cover broken: the page's four-cover mosaic. */
    private val fourCovers = Item(
        id = 52, type = "artist", title = "Four Covers",
        albums = listOf('x', 'p', 'p', 'p').mapIndexed { n, kind -> Item(id = 53 + n, type = "album", title = "Cover ${n + 1}", artwork = Artwork(poster = art(kind, 53 + n))) },
    )

    /** The Long Run: Specials and Seasons 1 to 25, four episodes each (more seasons than tabs fit on its page). */
    private val longRunRef = ItemRef(600, "show", "The Long Run", artwork = Artwork(poster = art('p', 600)))

    private fun longRunSeasonRef(number: Int) = ItemRef(601 + number, "season", if (number == 0) "Specials" else "Season $number", index = number)

    private fun longRunEpisode(season: Int, number: Int) = Item(
        id = 10_000 + season * 100 + number, type = "episode", title = "Long Run ${season}x$number", index = number, parentIndex = season,
        durationSeconds = 2700.0, grandparent = longRunRef, parent = longRunSeasonRef(season), show = longRunRef, season = longRunSeasonRef(season),
        artwork = Artwork(thumb = art('p', 10_000 + season * 100 + number)), userState = UserState(durationSeconds = 2700.0),
    )

    private val longRunSeasons = (0..25).map { number ->
        Item(
            id = 601 + number, type = "season", title = if (number == 0) "Specials" else "Season $number", index = number, parent = longRunRef,
            userState = UserState(leafCount = 4), episodes = (1..4).map { longRunEpisode(number, it) },
        )
    }

    private val longRun = Item(
        id = 600, type = "show", title = "The Long Run", year = 1999, artwork = Artwork(poster = art('p', 600)), overview = "Twenty-five seasons and some specials.",
        userState = UserState(leafCount = 104), seasonCount = 26, seasons = longRunSeasons.map { it.copy(episodes = emptyList()) },
        nextEpisode = EpisodeRef(longRunEpisode(1, 1).id, "Long Run 1x1", 1, 1, 2700.0),
    )

    /** Four Seasons: four seasons of three episodes (its tabs fit). */
    private val fourSeasonsRef = ItemRef(700, "show", "Four Seasons")

    private val fourSeasonsSeasons = (1..4).map { number ->
        val seasonRef = ItemRef(700 + number, "season", "Season $number", index = number)
        Item(
            id = 700 + number, type = "season", title = "Season $number", index = number, parent = fourSeasonsRef, userState = UserState(leafCount = 3),
            episodes = (1..3).map {
                Item(
                    id = 13_000 + number * 100 + it, type = "episode", title = "Four Seasons ${number}x$it", index = it, parentIndex = number, durationSeconds = 1800.0,
                    grandparent = fourSeasonsRef, parent = seasonRef, show = fourSeasonsRef, season = seasonRef,
                )
            },
        )
    }

    private val fourSeasons = Item(
        id = 700, type = "show", title = "Four Seasons", year = 2015, artwork = Artwork(poster = art('p', 700)), userState = UserState(leafCount = 12),
        seasonCount = 4, seasons = fourSeasonsSeasons.map { it.copy(episodes = emptyList()) },
        nextEpisode = EpisodeRef(13_101, "Four Seasons 1x1", 1, 1, 1800.0),
    )

    /** The Long Season: a first season of 150 episodes (numbers of three digits). */
    private val longSeasonRef = ItemRef(800, "show", "The Long Season")

    private val longSeasonOneRef = ItemRef(801, "season", "Season 1", index = 1)

    private val longSeasonOneItem = Item(
        id = 801, type = "season", title = "Season 1", index = 1, parent = longSeasonRef, userState = UserState(leafCount = 150),
        episodes = (1..150).map {
            Item(
                id = 14_000 + it, type = "episode", title = "Long Season $it", index = it, parentIndex = 1, durationSeconds = 1500.0,
                grandparent = longSeasonRef, parent = longSeasonOneRef, show = longSeasonRef, season = longSeasonOneRef,
                artwork = Artwork(thumb = art('p', 14_000 + it)),
            )
        },
    )

    private val longSeasonShow = Item(
        id = 800, type = "show", title = "The Long Season", year = 2005, artwork = Artwork(poster = art('p', 800)), userState = UserState(leafCount = 150),
        seasonCount = 1, seasons = listOf(longSeasonOneItem.copy(episodes = emptyList())),
        nextEpisode = EpisodeRef(14_001, "Long Season 1", 1, 1, 1500.0),
    )

    private val titles: Map<Int, Item> = (
        listOf(dune, long, zero, unavailable, show, seasonOneItem, seasonTwoItem, emptyShow, oddShow, oddSeason, album, emptyAlbum, silentAlbum, artist, lonelyArtist, fourCovers,
            Item(id = 27, type = "episode", title = "Orphan Episode", index = 1, parentIndex = 1)) +
            seasonOneItem.episodes + seasonTwoItem.episodes + album.tracks + silentAlbum.tracks + oddSeason.episodes + moreOfSeasonOne +
            listOf(longRun, fourSeasons) + longRunSeasons + longRunSeasons.flatMap { it.episodes } + fourSeasonsSeasons + fourSeasonsSeasons.flatMap { it.episodes } +
            listOf(longSeasonShow, longSeasonOneItem) + longSeasonOneItem.episodes
        ).associateBy { it.id }

    private val homes = AtomicInteger()

    /**
     * Home: featured titles and rows, with a duplicated card and row id, an empty row, a row of one and a long one. Each
     * answer's Continue watching differs from the one before (a title watched elsewhere moves up, one finished goes).
     */
    /** Films added to the library ahead of the others (Movies' grid lists them first), as a test adds them. */
    @Volatile var addedFilms = 0

    /**
     * Movies' grid as this many films in title order, spread over "#" and A to Z (an equal share each; Q and X have
     * none), in place of its own titles, as a test sets.
     */
    @Volatile var spreadFilms = 0

    /** Whether `GET items/index` answers (as the server does), and how many times it was asked. */
    @Volatile var letterIndex = true
    val indexAsks = AtomicInteger()

    /** More shows in TV Shows (shows of their own, each a copy of Severance), and shows added ahead of them, as a test sets. */
    @Volatile var moreShows = 0
    @Volatile var addedShows = 0

    /** Rows added at the top of Home, under Continue watching, as a test adds them. */
    @Volatile var rowsAbove = 0

    /** Albums added ahead of the others (Music's grid lists them first), as a test adds them. */
    @Volatile var addedAlbums = 0

    /** Season one's last episode (26) followed by season two's (28, then 29), for an autoplay chain of four hops. */
    @Volatile var chainOn = false

    /** Every third playback start answered busy (503), as a loaded server does; off for a chain that must start each episode. */
    @Volatile var busyEveryThird = true

    /** The playback sessions the server made (with their title) and those ended, by id. */
    val sessionsMade: Map<String, Int> get() = HashMap(sessionItems)
    val sessionsEnded: MutableSet<String> = java.util.concurrent.ConcurrentHashMap.newKeySet<String>()

    /** The titles marked watched on the server (by `POST /items/{id}/watched`; `DELETE` takes one off). */
    val watched: MutableSet<Int> = java.util.concurrent.ConcurrentHashMap.newKeySet<Int>()
    private val watchWritten: MutableSet<Int> = java.util.concurrent.ConcurrentHashMap.newKeySet<Int>()

    /** [id] marked watched on the server from elsewhere (another device): its answers have it so from now on. */
    fun markedWatchedElsewhere(id: Int) {
        watched += id
        watchWritten += id
    }

    private fun extraShow(id: Int) = show.copy(id = id, title = "Show $id")

    /** Every card but Continue watching's carries a server-made preview clip (as /home sends them when previews are on). */
    @Volatile var previews = false

    private fun withPreviews(rows: List<HomeRow>): List<HomeRow> = if (!previews) rows else rows.map { row ->
        if (row.kind == "continue") row else row.copy(items = row.items.map { it.copy(previewUrl = "/api/media/v1/previews/clip0000000000${it.id}.mp4") })
    }

    fun home(): MockResponse = json(
        HomePage.serializer(),
        HomePage(
            featured = listOf(dune, long, show, emptyShow, zero, film(1003).copy(artwork = Artwork())),
            rows = withPreviews(listOf(
                HomeRow("continue", "Continue Watching", "continue", continueWatching(homes.getAndIncrement())),
            ) + (0 until rowsAbove).map { HomeRow("added$it", "Added $it", "posters", (1100 + it * 10 until 1110 + it * 10).map { id -> film(id) }) } + listOf(
                HomeRow("empty", "Nothing Here", "posters", emptyList()),
                HomeRow("one", "Just One", "posters", listOf(long)),
                HomeRow("many", longTitle, "posters", (1000..1059).map { film(it) }),
                HomeRow("shows", "Shows", "posters", listOf(show, emptyShow, oddShow)),
                HomeRow("music", "Music", "squares", listOf(album, emptyAlbum, artist)),
                HomeRow("dup", "Twice", "posters", listOf(film(1004), film(1004))),
                HomeRow("dup", "Twice Again", "posters", listOf(film(1005))),
                HomeRow("odd", "", "unknown-kind", listOf(Item(id = 9999, type = "movie", title = ""))),
            )),
        ),
    )

    /** The profile's preferences as the server answers them (autoplay on by default). */
    @Volatile var preferences = "{}"

    /** Continue watching as a test sets it (titles by id, in order), instead of the turning row. */
    @Volatile var continueIds: List<Int>? = null

    /** How many films a filtered Movies grid finds, when a test sets it (a short grid: one line, not filled). */
    @Volatile var filteredMovies: Int? = null

    /**
     * The Watched filter as the server applies it, when a test sets it: Unwatched (`watched=false`) lists no title marked
     * watched here, Watched (`true`) only those (a title marked on its page leaves the grid as it is asked again).
     */
    @Volatile var watchedFilterApplies = false

    /**
     * A title's page as a playback left it, when a test sets it ([pagesShowPlayed]): a film's page shows where it was
     * played to. And Severance as not begun ([showStart] "none": no next episode; "first": its first episode, not
     * started), its next episode the one played once one of its episodes is.
     */
    @Volatile var pagesShowPlayed = false
    @Volatile var showStart: String? = null

    /** How late a title's page is answered (ms), when a test sets it: the server slow, as the TV's can be. */
    @Volatile var pageAnswerDelayMs = 0L

    /** How late a grid's first page is answered (ms), when a test sets it: a sort or filter answered as the TV's was. */
    @Volatile var gridAnswerDelayMs = 0L

    /**
     * A quality asked of Direct Play leaves it, as on the server ([patchLeavesDirect]): a lower quality answers a repackaged
     * stream (HLS) with the file's tracks, its PGS burned in when asked (refused, 422, with [burnRefused]); Auto or
     * Original answers Direct Play again.
     */
    @Volatile var patchLeavesDirect = false
    @Volatile var burnRefused = false

    private fun continueWatching(answer: Int): List<Item> {
        continueIds?.let { ids ->
            val listed = ids.mapNotNull { titles[it] }.map(::watchedAsKept).map(::played)
            val logo = continueLogo ?: return listed
            return listed.map { it.copy(artwork = it.artwork.copy(thumb = art('p', it.id), logo = art(logo, it.id))) }
        }
        val all = listOf(seasonOneItem.episodes[2], dune, zero, titles.getValue(27), dune, seasonOneItem.episodes[1])
        val turned = all.drop(answer % all.size) + all.take(answer % all.size)
        return if (answer % 3 == 2) turned.drop(1) else turned
    }

    /** Every other request of the API (null: a 404). */
    fun answer(seen: FakeSnacks.Seen): MockResponse? {
        val path = seen.path.substringBefore('?')
        val params = seen.path.substringAfter('?', "").split('&').filter { it.isNotEmpty() }
            .map { URLDecoder.decode(it.substringBefore('='), "UTF-8") to URLDecoder.decode(it.substringAfter('=', ""), "UTF-8") }
        if (path.startsWith("${API}artwork/")) return picture(path.substringAfterLast('/'))
        if (path.startsWith("/stream/")) return stream(path)
        if (path.startsWith("/files/") || path.startsWith("/subs/")) return directMedia(seen, path)
        if (path.startsWith("/hls/")) return hls(path)
        if (!path.startsWith(API)) return null
        val p = path.removePrefix(API)
        val id = Regex("^[a-z]+/(\\d+)").find(p)?.groupValues?.get(1)?.toIntOrNull()
        return when {
            seen.method == "GET" && p == "items" -> items(params.toMap(), params)
            seen.method == "GET" && p == "items/index" -> letterIndexAnswer(params.toMap(), params)
            seen.method == "GET" && p.matches(Regex("items/\\d+")) -> item(id!!)
            p.matches(Regex("items/\\d+/state")) -> {
                val wanted = seen.body.contains("true")
                if (wanted) myList += id!! else myList -= id!!
                changed(id, (titles[id]?.userState ?: UserState()).copy(inMyList = wanted))
            }
            // (The title's state as the server keeps it: still on My List if it was.)
            p.matches(Regex("items/\\d+/watched")) -> {
                if (seen.method == "POST") watched += id!! else watched -= id!!
                watchWritten += id
                val state = UserState(completed = seen.method == "POST", inMyList = id in myList)
                // (A Severance episode: the answer carries the show's next episode, as the server's does.)
                if (id in severanceEpisodeIds()) raw(
                    200,
                    """{"changed":[{"id":$id,"userState":${SnacksJson.encodeToString(UserState.serializer(), state)}}],"nextEpisode":${severanceNext()?.let { SnacksJson.encodeToString(EpisodeRef.serializer(), it) } ?: "null"}}""",
                ) else changed(id, state)
            }
            p.matches(Regex("items/\\d+/played")) -> raw(200, """{"changed":[]}""")
            p.startsWith("me/continue/") -> raw(200, """{"changed":[{"id":${p.substringAfterLast('/')}}]}""")
            p == "me/preferences" -> {
                // A change kept as the server keeps it (only the fields sent), the whole set answered.
                if (seen.method == "PUT" || seen.method == "PATCH") {
                    val now = kotlinx.serialization.json.Json.parseToJsonElement(preferences).jsonObject.toMutableMap()
                    now.putAll(kotlinx.serialization.json.Json.parseToJsonElement(seen.body).jsonObject)
                    preferences = kotlinx.serialization.json.JsonObject(now).toString()
                }
                raw(200, preferences)
            }
            p == "libraries" -> raw(
                200,
                """{"items":[{"id":1,"name":"Movies","kind":"movie","itemCounts":{"movie":130}},{"id":2,"name":"","kind":"music","itemCounts":{}},{"id":3,"name":"Shows","kind":"show"}]}""",
            )
            p.matches(Regex("people/\\d+")) -> person(id!!)
            p == "search" -> search(params.toMap())
            seen.method == "POST" && p == "playback/sessions" -> {
                creates += seen.body
                session(Regex("\"itemId\":(\\d+)").find(seen.body)?.groupValues?.get(1)?.toIntOrNull() ?: 0, seen.body)
            }
            p.matches(Regex("playback/sessions/[^/]+/progress")) -> {
                progressReports += (sessionItems[p.substringAfter("playback/sessions/").substringBefore('/')] ?: 0) to seen.body
                raw(200, if (sessions.get() % 2 == 0) "{}" else """{"expiresAt":null,"stored":false}""")
            }
            seen.method == "PATCH" && p.startsWith("playback/sessions/") -> patched(seen, p.removePrefix("playback/sessions/"))
            seen.method == "DELETE" && p.startsWith("playback/sessions/") -> {
                // The session ended: the server keeps where it was (a minute in). The final position it was told, as sent.
                sessionItems[p.removePrefix("playback/sessions/")]?.let { item ->
                    val told = params.firstOrNull { it.first == "positionSeconds" }?.second
                    endPositions.add(item to told)
                    // (A Direct Play episode's end, as the server judges it: watched at 90 % or past the credits marker.)
                    told?.toDoubleOrNull()?.let { at ->
                        if (endsJudged && episodesDirect && item in 24..29 && (at >= 0.9 * episodeSeconds || episodeCredits?.let { at >= it } == true)) {
                            watched += item
                            watchWritten += item
                        }
                    }
                }
                sessionsEnded += p.removePrefix("playback/sessions/")
                sessionItems[p.removePrefix("playback/sessions/")]?.let { playedTo[it] = 60.0 }
                MockResponse().setResponseCode(204)
            }
            p.startsWith("trickplay/") -> raw(200, """{"intervalSeconds":0,"tileWidth":0,"tileHeight":0,"columns":0,"rows":0,"sheets":[]}""")
            else -> null
        }
    }

    private fun item(id: Int): MockResponse {
        if (pageAnswerDelayMs > 0) Thread.sleep(pageAnswerDelayMs)
        return itemNow(id)
    }

    private fun itemNow(id: Int): MockResponse = when (id) {
        5 -> raw(500, """{"error":"server_error","message":"Something broke."}""")
        6 -> raw(200, "")
        7 -> raw(200, "{not json")
        // Nulls where the contract has values (read as the defaults), negative lengths.
        8 -> raw(
            200,
            """{"id":8,"type":"movie","title":null,"genres":null,"artwork":null,"userState":null,"cast":[{"personId":null,"name":null,"character":null}],"durationSeconds":-5.0,""" +
                """"runtimeMinutes":-1,"communityRating":-1.0,"playTarget":{"itemId":8,"positionSeconds":-10,"durationSeconds":0}}""",
        )
        // A member of the wrong type: the whole answer is unreadable.
        9 -> raw(200, """{"id":9,"type":"movie","title":"Wrong types","year":"nineteen","cast":{}}""")
        20 -> if (showStart != null) json(Item.serializer(), begun(listed(show)))
            // (Once one of its episodes was marked or unmarked here: its next episode as the server's rule has it now.)
            else json(Item.serializer(), played(listed(show)).let { title -> if (severanceEpisodeIds().any { it in watchWritten }) title.copy(nextEpisode = severanceNext()) else title })
        else -> (if (id == 21 && longSeasonOne) seasonOneItem.copy(episodes = seasonOneItem.episodes + moreOfSeasonOne) else titles[id])
            // (A season's episodes each as the server keeps it: one marked or unmarked watched here shows so.)
            ?.let { json(Item.serializer(), played(listed(it)).let { title -> if (title.episodes.isEmpty()) title else title.copy(episodes = title.episodes.map { episode -> played(watchedAsKept(episode)) }) }) }
            ?: if (id in 1000..1299) json(Item.serializer(), listed(film(id).copy(cast = cast.take(2), related = listOf(film(id + 1)))).let { if (pagesShowPlayed) played(it) else it }) else if (id in 2000..2199) json(Item.serializer(), played(listed(extraShow(id)))) else null
    } ?: raw(404, """{"error":"not_found","message":"Not found."}""")

    /** A grid's titles, as the server lists them for [query] (`GET items` and `GET items/index` alike). */
    private fun gridTitles(type: String, query: Map<String, String>, all: List<Pair<String, String>>): List<Item> {
        val pool = when (type) {
            "movie" -> if (spreadFilms > 0) (0 until spreadFilms).map(::spreadFilm) else (1200 until 1200 + addedFilms).map { film(it) } + listOf(dune, long, zero, unavailable, Item(id = 8, type = "movie", title = "Nulls")) + (1000..1124).map { film(it) }
            "show" -> (2100 until 2100 + addedShows).map(::extraShow) + listOf(show, emptyShow, oddShow) + (2000 until 2000 + moreShows).map(::extraShow)
            "album" -> (4100 until 4100 + addedAlbums).map { emptyAlbum.copy(id = it, title = "Album $it") } + listOf(album, emptyAlbum, silentAlbum)
            "artist" -> listOf(artist, lonelyArtist)
            else -> emptyList()
        }
        val filtered = all.filter { it.first !in setOf("type", "sort", "skip", "take") }
        val chosen = when {
            filtered.any { it.second.contains("Empty") || it.second == "1900" } -> emptyList()
            filtered.isNotEmpty() -> pool.filterIndexed { i, _ -> i % 3 == 0 }.let { found -> filteredMovies?.takeIf { type == "movie" }?.let { found.take(it) } ?: found }
            else -> pool
        }
        val chosenNow = if (!watchedFilterApplies) chosen else when (query["watched"]) {
            "false" -> chosen.filter { watchedAsKept(it).userState.completed != true }
            "true" -> chosen.filter { watchedAsKept(it).userState.completed == true }
            else -> chosen
        }
        return chosenNow
    }

    /** `GET items/index` ([letterIndex]): the grid's titles by first letter, as the server counts them. */
    private fun letterIndexAnswer(query: Map<String, String>, all: List<Pair<String, String>>): MockResponse {
        indexAsks.incrementAndGet()
        if (!letterIndex) return raw(404, """{"error":"not_found","message":"Not found."}""")
        val entries = lettersOf(gridTitles(query["type"] ?: "movie", query, all))
            .joinToString(",") { (letter, offset, count) -> """{"letter":"$letter","offset":$offset,"count":$count}""" }
        return raw(200, """{"letters":[$entries]}""")
    }

    /**
     * Each letter ("#", then A to Z), the place of its first title and its count, as the server's index gives them: the
     * titles counted by first letter, the places in that order (the grid's own when its titles are in title order).
     */
    private fun lettersOf(titles: List<Item>): List<Triple<String, Int, Int>> {
        val counts = titles.groupingBy { title -> title.title.firstOrNull()?.uppercaseChar()?.takeIf { it in 'A'..'Z' }?.toString() ?: "#" }.eachCount()
        var offset = 0
        return (listOf("#") + ('A'..'Z').map { it.toString() }).map { letter ->
            val count = counts[letter] ?: 0
            Triple(letter, offset, count).also { offset += count }
        }
    }

    /** The Movies grid's letters (title A to Z, no filters), as `GET items/index` gives them. */
    fun movieLetters(): List<Triple<String, Int, Int>> = lettersOf(gridTitles("movie", emptyMap(), emptyList()))

    /** The title of the [n]th of the films spread over the alphabet ([spreadFilms]). */
    fun spreadTitle(n: Int): String {
        val share = spreadFilms / SPREAD_LETTERS.size
        val letter = SPREAD_LETTERS[minOf(n / share, SPREAD_LETTERS.size - 1)]
        return "${SPREAD_WORDS.getValue(letter)} %04d".format(n)
    }

    private fun spreadFilm(n: Int) = film(10_000 + n, spreadTitle(n))

    private fun items(query: Map<String, String>, all: List<Pair<String, String>>): MockResponse {
        val type = query["type"] ?: "movie"
        if (query["inMyList"] == "true") {
            val listedTitles = (listOf(dune, long, zero, unavailable, show, emptyShow, oddShow) + (1000..1124).map { film(it) }).filter { it.id in myList }.map(::listed)
            val items = listedTitles.joinToString(",") { SnacksJson.encodeToString(Item.serializer(), it) }
            return raw(200, """{"items":[$items],"total":${listedTitles.size}}""")
        }
        val chosenNow = gridTitles(type, query, all)
        val skip = query["skip"]?.toIntOrNull() ?: 0
        val take = query["take"]?.toIntOrNull() ?: 50
        if (skip == 0 && gridAnswerDelayMs > 0) Thread.sleep(gridAnswerDelayMs)
        // A grid's later pages: failing, or held on the server until let go (at most 10 s).
        if (skip > 0) laterPageAsks.incrementAndGet() else firstPageAsks.incrementAndGet()
        if (skip > 0 && laterPagesFail) return raw(500, """{"error":"server_error","message":"Something broke."}""")
        if (skip > 0) {
            var waited = 0
            while (laterPagesHeld && waited++ < 2000) Thread.sleep(5)
            // (Failing as it is let go: a page late, then failed.)
            if (laterPagesFail) return raw(500, """{"error":"server_error","message":"Something broke."}""")
        }
        // The total claims more than there is for shows (a library changing under the grid).
        val total = if (type == "show" && moreShows == 0) 50 else chosenNow.size
        // (Each as the server now keeps it: marked or unmarked watched here.)
        val page = chosenNow.drop(skip).take(take).map(::watchedAsKept)
        val facets = """{"genres":[{"name":"Drama","count":30},{"name":"","count":0},{"name":"Empty","count":0},{"name":"${longTitle}","count":1}],""" +
            """"decades":[{"decade":2020,"count":10},{"decade":0,"count":0},{"decade":1900,"count":1}],"contentRatings":[{"rating":"PG","count":3},{"rating":"","count":1}],""" +
            """"resolutions":[{"name":"4K","count":2},{"name":"","count":0}],"hdr":0}"""
        val items = page.joinToString(",") { SnacksJson.encodeToString(Item.serializer(), it) }
        return raw(200, """{"items":[$items],"total":$total,"facets":$facets}""")
    }

    private fun person(id: Int): MockResponse? = when (id) {
        301 -> json(PersonPage.serializer(), PersonPage(Person(301, "Britt Lower", art('p', 301)), listOf(dune, show, long, zero, emptyShow)))
        302 -> json(PersonPage.serializer(), PersonPage(Person(302, ""), emptyList()))
        304 -> json(PersonPage.serializer(), PersonPage(Person(304, "Ben Stiller"), listOf(show)))
        in 401..460 -> json(PersonPage.serializer(), PersonPage(Person(id, "Person $id"), listOf(film(1000 + id % 30))))
        else -> null
    }

    private fun search(query: Map<String, String>): MockResponse {
        val q = query["q"].orEmpty().lowercase()
        if (q.contains('x')) return raw(500, """{"error":"server_error","message":"Search broke."}""")
        if (q.contains('q')) return raw(200, """{"query":"$q","groups":[]}""")
        val types = query["types"].orEmpty().split(',')
        val groups = types.joinToString(",") { type ->
            val found = if (q.length > 6) emptyList() else when (type) {
                // "mat" finds no films (the next section comes first); "ma" finds them again.
                "movie" -> if (q == "mat") emptyList() else listOf(dune, long, zero) + (1000..1010).map { film(it) }
                "show" -> listOf(show, emptyShow)
                "episode" -> listOf(seasonOneItem.episodes[2], titles.getValue(27))
                "artist" -> listOf(artist, lonelyArtist)
                "album" -> listOf(album, emptyAlbum)
                "track" -> listOf(album.tracks[0], album.tracks[2])
                else -> emptyList()
            }
            """{"type":"$type","items":[${found.joinToString(",") { SnacksJson.encodeToString(Item.serializer(), it) }}]}"""
        }
        return raw(200, """{"query":"$q","groups":[$groups]}""")
    }

    /** A playback session: the zero-length film's has no length and backwards markers; every third start is refused. */
    private fun session(itemId: Int, body: String = ""): MockResponse {
        val n = sessions.incrementAndGet()
        if (itemId == 4) return raw(409, """{"error":"not_playable","message":"This title can't be played."}""")
        if (busyEveryThird && n % 3 == 0) return raw(503, """{"error":"busy","message":"The server is busy.","retryAfterSeconds":0}""")
        sessionItems["fuzzsession$n"] = itemId
        // Where the playback is, as the server learns it from the progress reports (a minute in).
        playedTo[itemId] = 60.0
        directFile?.takeIf { itemId == 1 }?.let { return if (defaultBurnsImage && "\"subtitleId\"" !in body) burnDefaultSession(n) else directSession(n, chosen = sidecarChosen && "\"subtitleId\":\"off\"" !in body) }
        hlsSegment?.takeIf { itemId == 1 }?.let { return hlsSession(n) }
        if (imageSubtitles && itemId == 1) return burnSession(n, null)
        if (episodesDirect && itemId in 24..29) return episodeDirect(n, itemId)
        if (carryVersions > 0 && itemId in 24..29) return carrySession(n, itemId, body)
        val zeroLength = itemId == 3
        return json(
            PlaybackSession.serializer(),
            PlaybackSession(
                sessionId = "fuzzsession$n", itemId = itemId, versionId = 11, method = if (n % 2 == 0) "transcode" else "direct",
                playbackUrl = "/stream/$n/main.m3u8", mimeType = "application/x-mpegURL",
                durationSeconds = if (zeroLength) 0.0 else 9960.0, startPositionSeconds = if (zeroLength) 50.0 else 0.0,
                audioTracks = listOf(SessionAudioTrack(0, "English", "en", "aac", 2, selected = true), SessionAudioTrack(7, "", null, "", 0)),
                subtitleTracks = listOf(SessionSubtitleTrack("s1", "English", "en", url = "/subs/1.vtt"), SessionSubtitleTrack("", "", imageBased = true)),
                markers = if (zeroLength) Markers(10.0, 5.0, -1.0) else Markers(30.0, 90.0, 9000.0),
                heartbeatSeconds = 0, leaseSeconds = 0,
                variants = listOf(SessionVariant("v0", "", 0, 0), SessionVariant("v1", "1080p", 1080, 8_000_000, "h264")),
                trickplayUrl = "${API}trickplay/$itemId/manifest.json",
                next = nextOf(itemId),
            ),
        )
    }

    /**
     * A stream: half are missing, half a playlist whose segment is missing. (A missing stream is a session the server no
     * longer has, as the app takes a 404 there: it is over, with no DELETE to come.) [streamsRefused]: every stream refused
     * (403) instead, the session kept until the app ends it.
     */
    private fun stream(path: String): MockResponse {
        val n = path.substringAfter("/stream/").substringBefore('/').toIntOrNull()
        if (streamsRefused) return raw(403, """{"error":"forbidden"}""")
        return if (path.endsWith(".m3u8") && n?.rem(2) == 0) {
            MockResponse().setResponseCode(200).setHeader("Content-Type", "application/x-mpegURL")
                .setBody("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:6\n#EXTINF:6.0,\nseg0.ts\n#EXT-X-ENDLIST\n")
        } else {
            n?.let { sessionsEnded += "fuzzsession$it" }
            raw(404, """{"error":"not_found"}""")
        }
    }

    /** Every stream refused (403): the player stops with an error, its session kept until the app ends it. */
    @Volatile var streamsRefused = false

    /**
     * Dune played Direct Play from this file (an MKV that carries subtitle tracks of its own: an embedded PGS, then an
     * embedded SRT, both marked default), with two subtitle tracks in its session: the file's PGS (image based, no url)
     * and an English text track served as a WebVTT sidecar ([sidecarVtt]), chosen ([sidecarChosen]).
     */
    @Volatile var directFile: ByteArray? = null
    @Volatile var sidecarVtt: String = "WEBVTT\n\n00:00:00.500 --> 00:00:02.500\nSIDECAR ONE\n\n00:00:05.500 --> 00:00:07.500\nSIDECAR TWO\n"
    @Volatile var sidecarChosen = true
    @Volatile var sidecarStatus = 200

    /** The sidecar's first requests cut off (the connection dropped once each request is read), as a flaky network does. */
    @Volatile var sidecarDrops = 0

    /** The sidecar requests the server answered, with their Authorization header (or none). */
    val sidecarAsked = java.util.concurrent.CopyOnWriteArrayList<String>()

    /** The sidecar paths asked for, in order. */
    val sidecarPaths = java.util.concurrent.CopyOnWriteArrayList<String>()

    /**
     * Holds the first sidecar answers until the test opens it, as a first conversion of a large file does (the server
     * reads the whole file first); [sidecarGateFirst] only the first request.
     */
    @Volatile var sidecarGate: java.util.concurrent.CountDownLatch? = null
    @Volatile var sidecarGateFirst = false

    /** The first sidecar answers "503 capacity" (still converting it), with Retry-After 1. */
    @Volatile var sidecarBusy = 0

    /** A second English text track ("English (SDH)", srt2), served as [sidecarVtt2]. */
    @Volatile var secondTextTrack = false
    @Volatile var sidecarVtt2: String = "WEBVTT\n\n00:00:00.000 --> 00:01:00.000\nSECOND TRACK\n"

    /** The Direct Play session's length (the file's own may be longer). */
    @Volatile var directSeconds = 10.0

    /**
     * The session names the file's own subtitle tracks as the server does (`e{streamIndex}`, with their codec): the PGS
     * (stream 0) and the SRT (stream 1, chosen) of pgs-srt.mkv. Off: the two are separate files (`pgs1`, `srt1`).
     */
    @Volatile var embeddedTracks = false

    /** Of the file's own tracks, only its PGS is in the session (a file whose only English track is PGS). */
    @Volatile var pgsOnly = false

    /**
     * The server's default subtitle rule ("always", English) picks the PGS, which it burns in: a create asking for no
     * subtitle answers a burn-in transcode with the PGS selected. Asked for "off" (create or PATCH), Direct Play with no
     * subtitle; PATCHed to the PGS, the burn-in again.
     */
    @Volatile var defaultBurnsImage = false

    private fun burnDefaultSession(n: Int): MockResponse {
        sessionItems["fuzzsession$n"] = 1
        return json(
            PlaybackSession.serializer(),
            PlaybackSession(
                sessionId = "fuzzsession$n", itemId = 1, versionId = 11, method = "transcode",
                playbackUrl = "/stream/$n/burn-e0.m3u8", mimeType = "application/x-mpegURL",
                durationSeconds = directSeconds, startPositionSeconds = 0.0,
                audioTracks = emptyList(),
                subtitleTracks = directTracks(n, false).map { if (it.id == "e0") it.copy(selected = true) else it },
                heartbeatSeconds = 0, leaseSeconds = 0, variants = emptyList(),
            ),
        )
    }

    private fun directTracks(n: Int, chosen: Boolean = sidecarChosen) = if (embeddedTracks) {
        listOfNotNull(
            SessionSubtitleTrack("e0", "English (PGS)", "eng", imageBased = true, codec = "hdmv_pgs_subtitle"),
            SessionSubtitleTrack("e1", "English", "eng", selected = chosen, url = "/subs/$n/e1.vtt", codec = "subrip").takeIf { !pgsOnly },
        )
    } else {
        listOfNotNull(
            SessionSubtitleTrack("pgs1", "English (PGS)", "en", imageBased = true),
            SessionSubtitleTrack("srt1", "English", "en", selected = sidecarChosen, url = "/subs/$n/srt1.vtt"),
            SessionSubtitleTrack("srt2", "English (SDH)", "en", url = "/subs/$n/srt2.vtt").takeIf { secondTextTrack },
        )
    }

    /** Dune repackaged (HLS, [hlsSegment]) after a quality asked of Direct Play: the file's tracks, its PGS burned in if asked. */
    private fun leftSession(n: Int, burned: Boolean): MockResponse = json(
        PlaybackSession.serializer(),
        PlaybackSession(
            sessionId = "fuzzsession$n", itemId = 1, versionId = 11, method = "transcode",
            playbackUrl = "/hls/$n/main.m3u8", mimeType = "application/x-mpegURL",
            durationSeconds = directSeconds, startPositionSeconds = 0.0,
            audioTracks = emptyList(),
            subtitleTracks = listOf(
                SessionSubtitleTrack("e0", "English (PGS)", "eng", imageBased = true, selected = burned, codec = "hdmv_pgs_subtitle"),
                SessionSubtitleTrack("e1", "English", "eng", url = "/subs/$n/e1.vtt", codec = "subrip"),
            ),
            heartbeatSeconds = 0, leaseSeconds = 0, variants = emptyList(),
        ),
    )

    private fun directSession(n: Int, chosen: Boolean = sidecarChosen): MockResponse = json(
        PlaybackSession.serializer(),
        PlaybackSession(
            sessionId = "fuzzsession$n", itemId = 1, versionId = 11, method = "directPlay",
            playbackUrl = "/files/$n/film.mkv", mimeType = "video/x-matroska",
            durationSeconds = directSeconds, startPositionSeconds = 0.0,
            audioTracks = emptyList(),
            subtitleTracks = directTracks(n, chosen),
            heartbeatSeconds = 0, leaseSeconds = 0, variants = emptyList(),
        ),
    )

    /**
     * Dune played over HLS ("transcode") from a 40 s VOD playlist of one MPEG-TS segment ([hlsSegment]: a subtitle-only
     * stream, which the player never plays), with the same subtitle tracks as Direct Play.
     */
    @Volatile var hlsSegment: ByteArray? = null

    private fun hlsSession(n: Int): MockResponse = json(
        PlaybackSession.serializer(),
        PlaybackSession(
            sessionId = "fuzzsession$n", itemId = 1, versionId = 11, method = "transcode",
            playbackUrl = "/hls/$n/main.m3u8", mimeType = "application/x-mpegURL",
            durationSeconds = 40.0, startPositionSeconds = 0.0,
            audioTracks = emptyList(),
            subtitleTracks = directTracks(n),
            heartbeatSeconds = 0, leaseSeconds = 0, variants = emptyList(),
        ),
    )

    private fun hls(path: String): MockResponse = when {
        path.endsWith(".m3u8") -> MockResponse().setResponseCode(200).setHeader("Content-Type", "application/x-mpegURL")
            .setBody("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:40\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXTINF:40.0,\nseg0.ts\n#EXT-X-ENDLIST\n")
        else -> hlsSegment?.let { bytes -> MockResponse().setResponseCode(200).setHeader("Content-Type", "video/mp2t").setBody(Buffer().write(bytes)) }
            ?: raw(404, """{"error":"not_found"}""")
    }

    /** The episode after [itemId] in its session ([chainOn]: season one's last runs on into season two). */
    private fun nextOf(itemId: Int): Item? = when {
        chainOn && itemId == 26 -> seasonTwoItem.episodes.first()
        chainOn && itemId == 28 -> seasonTwoItem.episodes.last()
        itemId in 24..26 -> seasonOneItem.episodes.firstOrNull { it.id == itemId + 1 }
        else -> null
    }

    /**
     * The episodes played Direct Play from [directFile] (its length in [episodeSeconds]), their credits marked at 1 s: Up
     * Next comes once the controls hide, and its countdown can run out while the file still plays.
     */
    @Volatile var episodesDirect = false
    @Volatile var episodeSeconds = 40.0

    /** A grid's pages after the first: answered with a server error ([laterPagesFail]), or held until let go ([laterPagesHeld]). */
    @Volatile var laterPagesFail = false
    @Volatile var laterPagesHeld = false

    /** How many times a grid's later page was asked for. */
    val laterPageAsks = java.util.concurrent.atomic.AtomicInteger()

    /** How many times a grid's first page was asked for (a grid loaded or asked again). */
    val firstPageAsks = java.util.concurrent.atomic.AtomicInteger()

    /** Continue watching's titles with a picture that loads and a logo of this kind ([picture]); null: as they are. */
    @Volatile var continueLogo: Char? = null

    /** Where those episodes' credits start (null: none marked; Up Next comes 30 s before the end). */
    @Volatile var episodeCredits: Double? = 1.0

    /** Ends of those episodes judged as the server does (a final position at 90 % or past the credits: watched). */
    @Volatile var endsJudged = false

    /**
     * Episodes 24 to 29 in [carryVersions] versions (none: as before), each file with English stereo AAC (index 1, the
     * default) and Japanese 5.1 AC-3 (index 2), and English and Japanese subtitles (e3, e4); their sessions list those
     * tracks, the ones the create asks for chosen.
     */
    @Volatile var carryVersions = 0

    /** Each progress report the server received: the title and the report's body, in order. */
    val progressReports = java.util.concurrent.CopyOnWriteArrayList<Pair<Int, String>>()

    /** Each session end the server received: the title and the final position it carried (null: none), in order. */
    val endPositions = java.util.concurrent.CopyOnWriteArrayList<Pair<Int, String?>>()

    /** The session create bodies the server received, in order. */
    val creates = java.util.concurrent.CopyOnWriteArrayList<String>()

    private fun carriedVersions(itemId: Int): List<Version> = (0 until carryVersions).map { n ->
        Version(
            id = itemId * 10 + n, label = if (n == 0) "1080p" else "4K",
            audio = listOf(
                com.snacks.player.tv.api.VersionAudio(1, "aac", 2, "eng", default = true),
                com.snacks.player.tv.api.VersionAudio(2, "ac3", 6, "jpn"),
            ),
            subtitles = listOf(
                com.snacks.player.tv.api.VersionSubtitle("e3", "embedded", "subrip", "eng"),
                com.snacks.player.tv.api.VersionSubtitle("e4", "embedded", "subrip", "jpn"),
            ),
        )
    }

    private fun carrySession(n: Int, itemId: Int, body: String): MockResponse {
        // The server's choice (PlaybackSessionService.CreateAsync): the track the create asks for, else the first in the
        // profile's preferred audio language (the default first), else the file's default — English (1).
        val preferred = runCatching {
            kotlinx.serialization.json.Json.parseToJsonElement(preferences).jsonObject["audioLanguage"]
                ?.let { (it as? kotlinx.serialization.json.JsonPrimitive)?.takeIf { p -> p !is kotlinx.serialization.json.JsonNull }?.content }
        }.getOrNull()?.let { mapOf("en" to "eng", "ja" to "jpn")[it] ?: it }
        val audio = Regex("\"audioIndex\":(\\d+)").find(body)?.groupValues?.get(1)?.toIntOrNull()
            ?: when (preferred) { "eng" -> 1; "jpn" -> 2; else -> null }
        val subtitle = Regex("\"subtitleId\":\"([^\"]*)\"").find(body)?.groupValues?.get(1)
        // ([directFile] set: played Direct Play from it, the file's own tracks as the player reads them.)
        val direct = directFile != null
        return json(
            PlaybackSession.serializer(),
            PlaybackSession(
                sessionId = "fuzzsession$n", itemId = itemId, versionId = itemId * 10, method = if (direct) "directPlay" else "directStream",
                playbackUrl = if (direct) "/files/$n/film.mkv" else "/stream/$n/main.m3u8", mimeType = if (direct) "video/x-matroska" else "application/x-mpegURL",
                durationSeconds = if (direct) directSeconds else 9960.0, startPositionSeconds = 0.0,
                audioTracks = listOf(
                    SessionAudioTrack(1, "English", "eng", "aac", 2, selected = audio != 2),
                    SessionAudioTrack(2, "Japanese", "jpn", "ac3", 6, selected = audio == 2),
                ),
                subtitleTracks = listOf(
                    SessionSubtitleTrack("e3", "English", "eng", selected = subtitle == "e3", url = "/subs/$n/e3.vtt", codec = "subrip"),
                    SessionSubtitleTrack("e4", "Japanese", "jpn", selected = subtitle == "e4", url = "/subs/$n/e4.vtt", codec = "subrip"),
                ),
                markers = Markers(30.0, 90.0, 9000.0),
                heartbeatSeconds = 0, leaseSeconds = 0,
                next = nextOf(itemId),
            ),
        )
    }

    private fun episodeDirect(n: Int, itemId: Int): MockResponse = json(
        PlaybackSession.serializer(),
        PlaybackSession(
            sessionId = "fuzzsession$n", itemId = itemId, versionId = 11, method = "directPlay",
            playbackUrl = "/files/$n/film.mkv", mimeType = "video/x-matroska",
            durationSeconds = episodeSeconds, startPositionSeconds = 0.0,
            audioTracks = emptyList(), subtitleTracks = emptyList(),
            markers = Markers(creditsStartSeconds = episodeCredits),
            heartbeatSeconds = 0, leaseSeconds = 0, variants = emptyList(),
            next = nextOf(itemId),
        ),
    )

    /**
     * Dune's sessions carry image subtitles too: "English (PGS)" (burned in on request), "English" (a VobSub the server
     * can't burn in: 422 subtitle_burnin_unavailable) and "English" (text, a WebVTT).
     */
    @Volatile var imageSubtitles = false

    /** The session PATCH bodies the server received, in order. */
    val patches = java.util.concurrent.CopyOnWriteArrayList<String>()

    private fun burnSession(n: Int, burned: String?): MockResponse = json(
        PlaybackSession.serializer(),
        PlaybackSession(
            sessionId = "fuzzsession$n", itemId = 1, versionId = 11, method = if (burned != null) "transcode" else "directStream",
            playbackUrl = if (burned != null) "/stream/$n/burn-$burned.m3u8" else "/stream/$n/main.m3u8", mimeType = "application/x-mpegURL",
            durationSeconds = 9960.0,
            subtitleTracks = listOf(
                SessionSubtitleTrack("pgs1", "English (PGS)", "eng", imageBased = true, selected = burned == "pgs1"),
                SessionSubtitleTrack("vob1", "English", "eng", imageBased = true),
                SessionSubtitleTrack("srt1", "English", "eng", url = "/subs/$n/srt1.vtt"),
            ),
            heartbeatSeconds = 0, leaseSeconds = 0,
        ),
    )

    /**
     * `PATCH /playback/sessions/{id}`: a subtitle asked for ([imageSubtitles]: burned in, refused, or off), else another
     * quality; the answer is a new session, and the old one ends with it (the app starts on the new one).
     */
    private fun patched(seen: FakeSnacks.Seen, id: String): MockResponse {
        patches += seen.body
        // An episode of [carryVersions] made again from the PATCH, as the server decides it: the track the PATCH names, else
        // the server's own choice (carrySession), at a new URL.
        sessionItems[id]?.takeIf { carryVersions > 0 && it in 24..29 }?.let { itemId ->
            sessionsEnded += id
            val n = sessions.incrementAndGet()
            sessionItems["fuzzsession$n"] = itemId
            return carrySession(n, itemId, seen.body)
        }
        val subtitle = Regex("\"subtitleId\":\"([^\"]*)\"").find(seen.body)?.groupValues?.get(1)
        if (patchLeavesDirect) {
            val quality = Regex("\"quality\":\"([^\"]*)\"").find(seen.body)?.groupValues?.get(1)
            val toDirect = quality == null || quality == "auto" || quality == "original"
            if (!toDirect && subtitle == "e0" && burnRefused) return raw(422, """{"error":"subtitle_burnin_unavailable","message":"This subtitle can't be burned in here."}""")
            sessionsEnded += id
            val n = sessions.incrementAndGet()
            sessionItems["fuzzsession$n"] = 1
            return if (toDirect) directSession(n, chosen = false) else leftSession(n, burned = subtitle == "e0")
        }
        if (subtitle == "vob1") return raw(422, """{"error":"subtitle_burnin_unavailable","message":"This subtitle can't be burned in here."}""")
        sessionsEnded += id
        if (defaultBurnsImage && subtitle != null) {
            val n = sessions.incrementAndGet()
            sessionItems["fuzzsession$n"] = 1
            return if (subtitle == "off") directSession(n, chosen = false) else burnDefaultSession(n)
        }
        if (!imageSubtitles || subtitle == null) return session(1)
        val n = sessions.incrementAndGet()
        sessionItems["fuzzsession$n"] = 1
        return burnSession(n, subtitle.takeIf { it == "pgs1" })
    }

    /** The Direct Play file and its WebVTT sidecar ([directFile]), as the server serves them. */
    private fun directMedia(seen: FakeSnacks.Seen, path: String): MockResponse? = when {
        path.startsWith("/files/") && path.endsWith("/film.mkv") -> directFile?.let { bytes ->
            MockResponse().setResponseCode(200).setHeader("Content-Type", "video/x-matroska").setBody(okio.Buffer().write(bytes))
        }
        path.startsWith("/subs/") && path.endsWith(".vtt") -> {
            sidecarAsked += seen.authorization.orEmpty()
            sidecarPaths += path
            val asked = sidecarAsked.size
            if (!sidecarGateFirst || asked == 1) sidecarGate?.await(90, java.util.concurrent.TimeUnit.SECONDS)
            when {
                asked <= sidecarDrops -> MockResponse().setSocketPolicy(okhttp3.mockwebserver.SocketPolicy.DISCONNECT_AFTER_REQUEST)
                // (503: busy converting it, as the server says, with its Retry-After.)
                asked <= sidecarBusy -> raw(503, """{"error":"capacity","message":"The subtitles could not be converted right now."}""").setHeader("Retry-After", "1")
                sidecarStatus == 503 -> raw(503, """{"error":"capacity","message":"The subtitles could not be converted right now."}""").setHeader("Retry-After", "10")
                sidecarStatus != 200 -> raw(sidecarStatus, """{"error":"not_found"}""")
                path.endsWith("/srt2.vtt") -> MockResponse().setResponseCode(200).setHeader("Content-Type", "text/vtt").setBody(sidecarVtt2)
                else -> MockResponse().setResponseCode(200).setHeader("Content-Type", "text/vtt").setBody(sidecarVtt)
            }
        }
        else -> null
    }

    /** Pictures: `p`/`l` a real PNG, `b` missing, `x` not a picture at all, `e` an empty answer. */
    private fun picture(token: String): MockResponse = when (token.firstOrNull()) {
        'p', 'l' -> MockResponse().setResponseCode(200).setHeader("Content-Type", "image/png").setBody(Buffer().write(PNG))
        'x' -> MockResponse().setResponseCode(200).setHeader("Content-Type", "image/webp").setBody("RIFF\u0000\u0000WEBPVP8 broken")
        'e' -> MockResponse().setResponseCode(200).setHeader("Content-Type", "image/webp").setBody("")
        else -> MockResponse().setResponseCode(404)
    }

    private fun changed(id: Int, state: UserState) = raw(200, """{"changed":[{"id":$id,"userState":${SnacksJson.encodeToString(UserState.serializer(), state)}}]}""")

    private fun <T> json(serializer: KSerializer<T>, value: T) = raw(200, SnacksJson.encodeToString(serializer, value))

    private fun raw(code: Int, body: String) = FakeSnacks.json(code, body)

    companion object {
        private const val API = "/api/media/v1/"

        /** The letters [spreadFilms] are spread over, in title order, and each one's word. */
        private val SPREAD_LETTERS = listOf("#") + ('A'..'Z').map { it.toString() }.filter { it != "Q" && it != "X" }
        private val SPREAD_WORDS = mapOf(
            "#" to "1st", "A" to "Arrival", "B" to "Bridge", "C" to "Canyon", "D" to "Delta", "E" to "Echo", "F" to "Falcon",
            "G" to "Garden", "H" to "Harbor", "I" to "Island", "J" to "Journey", "K" to "Kingdom", "L" to "Lantern",
            "M" to "Meadow", "N" to "Night", "O" to "Ocean", "P" to "Prairie", "R" to "River", "S" to "Summit",
            "T" to "Tundra", "U" to "Union", "V" to "Vale", "W" to "Willow", "Y" to "Yonder", "Z" to "Zenith",
        )

        /** A 1×1 PNG. */
        private val PNG: ByteArray = java.util.Base64.getDecoder()
            .decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==")
    }
}
