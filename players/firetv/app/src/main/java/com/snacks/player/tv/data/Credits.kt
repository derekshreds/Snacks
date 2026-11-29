package com.snacks.player.tv.data

import com.snacks.player.tv.api.CastMember
import com.snacks.player.tv.api.CrewMember
import com.snacks.player.tv.api.Item
import kotlin.math.PI
import kotlin.math.cos
import kotlin.math.pow
import kotlin.math.roundToInt
import kotlin.math.sin

/** One Cast & crew card: a person once, with every role they have on the title. */
data class PersonCard(val key: String, val personId: Int?, val name: String, val profile: String?, val roles: List<String>) {
    val role: String get() = roles.joinToString(" / ")
}

/** A person page's sections (the desktop's personSections). */
data class PersonSections(val knownFor: List<Item>, val filmography: List<Pair<Int?, List<Item>>>, val summary: String)

/** Credits and the About facts as the desktop title page shows them (renderer/js/views/detail-model.js). Pure: unit-tested. */
object Credits {
    private val WRITER_JOBS = setOf("writer", "screenplay", "story", "novel", "teleplay", "author", "characters")
    private val CREATOR_JOBS = setOf("creator", "created by", "series creator")
    private val PERSON_TYPES = setOf("movie", "show", "season", "episode")

    data class Groups(val directors: List<CrewMember>, val writers: List<CrewMember>, val creators: List<CrewMember>)

    /** The cast in billing order, one card per person (several characters joined). */
    fun castPeople(cast: List<CastMember>): List<PersonCard> {
        val people = LinkedHashMap<String, PersonCard>()
        for (member in cast) {
            if (member.name.isBlank()) continue
            val key = keyOf(member.personId, member.name)
            val known = people[key]
            if (known != null) {
                val character = member.character
                if (!character.isNullOrBlank() && character !in known.roles) people[key] = known.copy(roles = known.roles + character)
                continue
            }
            people[key] = PersonCard(key, member.personId.takeIf { it > 0 }, member.name, member.profile, listOfNotNull(member.character?.takeIf { it.isNotBlank() }))
        }
        return people.values.toList()
    }

    /** Crew → directors, writers and creators, each person once; a creator who also wrote reads once, as the creator. */
    fun groups(crew: List<CrewMember>): Groups {
        val directors = LinkedHashMap<String, CrewMember>()
        val writers = LinkedHashMap<String, CrewMember>()
        val creators = LinkedHashMap<String, CrewMember>()
        for (member in crew) {
            if (member.name.isBlank()) continue
            val job = member.job.trim().lowercase()
            val key = keyOf(member.personId, member.name)
            when {
                job == "director" -> directors[key] = member
                job in CREATOR_JOBS -> creators[key] = member
                job in WRITER_JOBS -> writers[key] = member
            }
        }
        creators.keys.forEach { writers.remove(it) }
        return Groups(directors.values.toList(), writers.values.toList(), creators.values.toList())
    }

    /** Cast & crew circles: the cast, then the creators and directors not already in it, with their role. */
    fun castAndCrew(cast: List<CastMember>, crew: List<CrewMember>): List<PersonCard> {
        val people = castPeople(cast).toMutableList()
        val groups = groups(crew)
        for ((list, role) in listOf(groups.creators to "Creator", groups.directors to "Director")) {
            for (member in list) {
                val key = keyOf(member.personId, member.name)
                val index = people.indexOfFirst { it.key == key }
                if (index >= 0) {
                    if (role !in people[index].roles) people[index] = people[index].copy(roles = people[index].roles + role)
                    continue
                }
                people += PersonCard(key, member.personId.takeIf { it > 0 }, member.name, null, listOf(role))
            }
        }
        return people
    }

    /** The About facts, in the desktop's order: Created by, Director(s), Writer(s), Studio, Released, Status, Genres, Rated. */
    fun about(item: Item): List<Pair<String, String>> {
        val groups = groups(item.crew)
        val rows = mutableListOf<Pair<String, String>>()
        fun names(list: List<CrewMember>) = list.joinToString(", ") { it.name }
        if (groups.creators.isNotEmpty()) rows += "Created by" to names(groups.creators)
        if (groups.directors.isNotEmpty()) rows += (if (groups.directors.size > 1) "Directors" else "Director") to names(groups.directors)
        if (groups.writers.isNotEmpty()) rows += (if (groups.writers.size > 1) "Writers" else "Writer") to names(groups.writers)
        item.studio?.takeIf { it.isNotBlank() }?.let { rows += "Studio" to it }
        releaseDate(item.releaseDate)?.let { rows += "Released" to it }
        item.status?.takeIf { it.isNotBlank() }?.let { rows += "Status" to it }
        if (item.genres.isNotEmpty()) rows += "Genres" to item.genres.joinToString(", ")
        item.contentRating?.takeIf { it.isNotBlank() }?.let { rows += "Rated" to it }
        return rows
    }

    private val MONTHS = listOf("Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec")
    private val DAY = Regex("^(\\d{4})-(\\d{2})-(\\d{2})")

    /** "Nov 11, 2016" from "2016-11-11" (or a full timestamp); null when unreadable. (No java.time: minSdk 25.) */
    fun releaseDate(value: String?): String? {
        val match = DAY.find(value ?: return null) ?: return null
        val (year, month, day) = match.destructured
        val name = MONTHS.getOrNull(month.toInt() - 1) ?: return null
        val date = day.toInt().takeIf { it in 1..31 } ?: return null
        return "$name $date, $year"
    }

    /** "Dir. Denis Villeneuve · With A, B and C" / "Created by …" (the header's people line); empty when nothing is known. */
    fun peopleLine(item: Item): String {
        val groups = groups(item.crew)
        val cast = castPeople(item.cast).map { it.name }.take(3)
        val lead = groups.directors.firstOrNull()?.let { "Dir. ${it.name}" } ?: groups.creators.firstOrNull()?.let { "Created by ${it.name}" }
        val with = if (cast.isEmpty()) null else "With " + list(cast)
        return listOfNotNull(lead, with).joinToString(" · ")
    }

    /** A person's titles: best-rated first (then newest) as Known for, all by year when there is more, and a count line. */
    fun personSections(items: List<Item>, known: Int = 8): PersonSections {
        val titles = items.filter { it.type in PERSON_TYPES }
        val sortTitle = compareBy<Item> { it.title.lowercase() }
        val knownFor = titles.sortedWith(
            compareByDescending<Item> { it.communityRating ?: -1.0 }.thenByDescending { it.year ?: 0 }.then(sortTitle),
        ).take(known)
        val byYear = titles.sortedWith(compareByDescending<Item> { it.year ?: -1 }.then(sortTitle)).groupBy { it.year }.toList()
        val filmography = if (titles.size > knownFor.size) byYear else emptyList()
        val movies = titles.count { it.type == "movie" }
        val shows = titles.size - movies
        val counts = listOfNotNull(
            movies.takeIf { it > 0 }?.let { if (it == 1) "1 movie" else "$it movies" },
            shows.takeIf { it > 0 }?.let { if (it == 1) "1 TV show" else "$it TV shows" },
        )
        return PersonSections(knownFor, filmography, if (counts.isEmpty()) "Nothing in your library yet" else counts.joinToString(" · ") + " in your library")
    }

    /** "AB" from "Amy Adams", "J" from "Jeremy"; "?" for nothing. */
    fun initials(name: String): String {
        val words = name.trim().split(Regex("\\s+")).filter { it.isNotEmpty() }
        if (words.isEmpty()) return "?"
        val letters = if (words.size == 1) listOf(words[0]) else listOf(words.first(), words.last())
        return letters.joinToString("") { String(Character.toChars(it.codePointAt(0))) }.uppercase()
    }

    private fun list(names: List<String>): String = when (names.size) {
        0 -> ""
        1 -> names[0]
        2 -> "${names[0]} and ${names[1]}"
        else -> names.dropLast(1).joinToString(", ") + ", and " + names.last()
    }

    private fun keyOf(personId: Int, name: String) = if (personId > 0) "id:$personId" else "name:$name"
}

/** The desktop's stable hues (renderer/js/views/home-reasons.js) and its OKLCH colours, as ARGB. Pure: unit-tested. */
object Hue {
    private const val MUDDY_FROM = 80
    private const val MUDDY_SPAN = 70

    /** FNV-1a over the code points, mod 360: same title, same tone, everywhere. */
    fun title(title: String): Int {
        var hash = 2166136261L
        var index = 0
        while (index < title.length) {
            val point = title.codePointAt(index)
            hash = hash xor point.toLong()
            hash = (hash * 16777619L) and 0xFFFFFFFFL
            index += Character.charCount(point)
        }
        return (hash % 360).toInt()
    }

    /** A person's or an artist's hue: the title hue spread over the circle minus the olive band. */
    fun avatar(name: String): Int {
        val hue = title(name) % (360 - MUDDY_SPAN)
        return if (hue >= MUDDY_FROM) hue + MUDDY_SPAN else hue
    }

    /** `oklch(l c h / alpha)` as ARGB (clamped to sRGB). */
    fun oklch(l: Double, c: Double, h: Double, alpha: Double = 1.0): Long {
        val rad = h * PI / 180
        val a = c * cos(rad)
        val b = c * sin(rad)
        val l1 = (l + 0.3963377774 * a + 0.2158037573 * b).pow(3)
        val m1 = (l - 0.1055613458 * a - 0.0638541728 * b).pow(3)
        val s1 = (l - 0.0894841775 * a - 1.2914855480 * b).pow(3)
        val r = 4.0767416621 * l1 - 3.3077115913 * m1 + 0.2309699292 * s1
        val g = -1.2684380046 * l1 + 2.6097574011 * m1 - 0.3413193965 * s1
        val bl = -0.0041960863 * l1 - 0.7034186147 * m1 + 1.7076147010 * s1
        fun channel(linear: Double): Long {
            val v = linear.coerceIn(0.0, 1.0)
            val encoded = if (v <= 0.0031308) 12.92 * v else 1.055 * v.pow(1 / 2.4) - 0.055
            return (encoded * 255).roundToInt().coerceIn(0, 255).toLong()
        }
        val alphaByte = (alpha.coerceIn(0.0, 1.0) * 255).roundToInt().toLong()
        return (alphaByte shl 24) or (channel(r) shl 16) or (channel(g) shl 8) or channel(bl)
    }

    /** OKLab (l, a, b) of an ARGB colour (alpha ignored). */
    fun oklab(argb: Long): DoubleArray {
        fun linear(byte: Long): Double {
            val v = byte / 255.0
            return if (v <= 0.04045) v / 12.92 else ((v + 0.055) / 1.055).pow(2.4)
        }
        val r = linear((argb shr 16) and 0xFF)
        val g = linear((argb shr 8) and 0xFF)
        val b = linear(argb and 0xFF)
        val l = Math.cbrt(0.4122214708 * r + 0.5363371519 * g + 0.0514459929 * b)
        val m = Math.cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b)
        val sv = Math.cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b)
        return doubleArrayOf(
            0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * sv,
            1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * sv,
            0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * sv,
        )
    }

    /** OKLCH (l, c, h in degrees) of an ARGB colour. */
    fun toOklch(argb: Long): DoubleArray {
        val (l, a, b) = oklab(argb)
        val h = Math.toDegrees(kotlin.math.atan2(b, a)).let { if (it < 0) it + 360 else it }
        return doubleArrayOf(l, kotlin.math.sqrt(a * a + b * b), h)
    }

    /** CSS `color-mix(in oklab, [a] weight, [b])`: [weight] of [a], the rest [b]; opaque. */
    fun mix(a: Long, b: Long, weight: Double): Long {
        val x = oklab(a)
        val y = oklab(b)
        val l = x[0] * weight + y[0] * (1 - weight)
        val aa = x[1] * weight + y[1] * (1 - weight)
        val bb = x[2] * weight + y[2] * (1 - weight)
        val c = kotlin.math.sqrt(aa * aa + bb * bb)
        val h = Math.toDegrees(kotlin.math.atan2(bb, aa))
        return oklch(l, c, h)
    }

    /** A title's light (home-reasons.js titleColors): its accent clamped to OKLCH L .62–.78, C .06–.17. */
    fun light(argb: Long): Long {
        val (l, c, h) = toOklch(argb)
        return oklch(l.coerceIn(0.62, 0.78), c.coerceIn(0.06, 0.17), h)
    }
}
