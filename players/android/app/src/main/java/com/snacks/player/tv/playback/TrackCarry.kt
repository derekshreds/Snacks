package com.snacks.player.tv.playback

/**
 * The viewer's audio and subtitle choice carried to the next title (Up Next, autoplay, the next-episode step): a direct
 * port of the desktop's track-carry.js. Pure.
 *
 * The server picks a title's tracks from the request or the profile's preferences only (it keeps no per-show memory), so
 * a choice made in the player's menus is the player's to carry. It is matched onto the next title's tracks by what the
 * viewer chose, never by id (stream ids and subtitle ids are per file):
 * - audio: by language, then the nearest channel count (the same codec breaks a tie);
 * - subtitles: by language, then forced and SDH as chosen, then text over image when text was chosen;
 * - "off": no full subtitles, but forced ones stay (the server's "off" drops them too): the next title's forced track in
 *   the language of the audio it plays, else off.
 * Matched ids go into the session create when the next title has one version (the server then picks the method once);
 * with several versions the player switches after the create ([matchOnSession] on the session's own lists).
 */
object TrackCarry {

    /** What the viewer chose in an audio track. */
    data class Audio(val language: String?, val channels: Int, val codec: String?)

    /** What the viewer chose in a subtitle track. */
    data class Subtitle(val language: String?, val forced: Boolean, val sdh: Boolean, val imageBased: Boolean)

    /** The viewer's carried choice: an audio track (null: none chosen), a subtitle track, "off" ([off]), or none. */
    data class Choice(val audio: Audio?, val subtitle: Subtitle?, val off: Boolean = false)

    /** An audio track to match: a session's (its index) or a version's. */
    data class AudioTrack(val index: Int, val language: String?, val channels: Int, val codec: String?, val default: Boolean = false, val selected: Boolean = false)

    /** A subtitle track to match. */
    data class SubtitleTrack(
        val id: String,
        val language: String?,
        val label: String? = null,
        val title: String? = null,
        val forced: Boolean = false,
        val hearingImpaired: Boolean = false,
        val imageBased: Boolean = false,
        val default: Boolean = false,
        val selected: Boolean = false,
    )

    /** The create's (or a switch's) track ids: each null when the server's own pick stands. */
    data class Ids(val audioIndex: Int?, val subtitleId: String?)

    const val OFF = "off"

    private val SDH = Regex("\\b(?:sdh|cc|hearing[ -]?impaired|hoh)\\b", RegexOption.IGNORE_CASE)

    /** A language code compared as the server writes it (ISO 639-2, e.g. "eng"); "und" and empty are unknown. */
    fun languageKey(language: String?): String? = language?.trim()?.lowercase()?.takeIf { it.isNotEmpty() && it != "und" }

    fun describeAudio(language: String?, channels: Int, codec: String?): Audio =
        Audio(languageKey(language), channels.coerceAtLeast(0), codec?.lowercase()?.takeIf { it.isNotEmpty() })

    fun describeSubtitle(track: SubtitleTrack): Subtitle = Subtitle(
        language = languageKey(track.language),
        forced = track.forced,
        sdh = track.hearingImpaired || SDH.containsMatchIn("${track.label.orEmpty()} ${track.title.orEmpty()}"),
        imageBased = track.imageBased,
    )

    /** The candidate audio track that best matches [wanted], or null (no track in its language: the server decides). */
    fun matchAudio(wanted: Audio?, candidates: List<AudioTrack>): AudioTrack? {
        val language = wanted?.language ?: return null
        val same = candidates.filter { languageKey(it.language) == language }
        if (same.isEmpty()) return null
        val channels = wanted.channels
        return same.sortedWith(
            compareBy<AudioTrack>(
                { if (channels != 0) kotlin.math.abs(it.channels - channels) else 0 },
                { if (wanted.codec != null && it.codec?.lowercase() == wanted.codec) 0 else 1 },
                { if (it.default) 0 else 1 },
            ),
        ).first()
    }

    /**
     * The candidate subtitle id that best matches [wanted] (a described track; null with [off]: "off"). [audioLanguage]:
     * the language of the audio the next title plays (for "off": its forced track). Returns an id, [OFF], or null (no
     * track in that language: the server's preferences decide).
     */
    fun matchSubtitle(wanted: Subtitle?, off: Boolean, candidates: List<SubtitleTrack>, audioLanguage: String? = null, readLanguage: String? = null, autoForced: Boolean = true): String? {
        if (off) {
            // Forced tracks kept out of automatic picks ([autoForced] false): off stays off.
            if (!autoForced) return OFF
            // Off keeps a forced track only in the language the viewer reads ([readLanguage]: their subtitle language, else
            // their audio language; with neither, the audio's): never a forced track in a foreign language.
            val audio = languageKey(audioLanguage)
            val read = languageKey(readLanguage) ?: audio
            val forced = if (audio != null && read == audio) candidates.firstOrNull { it.forced && languageKey(it.language) == audio } else null
            return forced?.id ?: OFF
        }
        val language = wanted?.language ?: return null
        // Forced tracks kept out of automatic picks: a regular or SDH choice never lands on one (a forced pick still carries).
        val same = candidates.filter { languageKey(it.language) == language && (autoForced || wanted.forced || !it.forced) }
        if (same.isEmpty()) return null
        return same.sortedWith(
            compareBy<SubtitleTrack>(
                { if (describeSubtitle(it).forced == wanted.forced) 0 else 1 },
                { if (describeSubtitle(it).sdh == wanted.sdh) 0 else 1 },
                { if (describeSubtitle(it).imageBased == wanted.imageBased) 0 else 1 },
                { if (it.default) 0 else 1 },
            ),
        ).first().id
    }

    /**
     * The create's track ids for the next title's one version (its [audio] and [subtitles] lists) from the carried
     * [carry]. [playingLanguage]: the language of the audio playing now (the forced-track language when no audio choice
     * is carried). Nulls let the server decide by the profile's preferences.
     */
    fun carryTracks(carry: Choice?, audio: List<AudioTrack>, subtitles: List<SubtitleTrack>, playingLanguage: String? = null, readLanguage: String? = null, autoForced: Boolean = true): Ids {
        val matched = carry?.audio?.let { matchAudio(it, audio) }
        val defaultAudio = audio.firstOrNull { it.default } ?: audio.firstOrNull()
        val audioLanguage = matched?.language ?: (if (carry?.audio != null) null else languageKey(playingLanguage)) ?: languageKey(defaultAudio?.language)
        val subtitleId = if (carry != null && (carry.subtitle != null || carry.off)) matchSubtitle(carry.subtitle, carry.off, subtitles, audioLanguage, readLanguage, autoForced) else null
        return Ids(matched?.index, subtitleId)
    }

    /**
     * The same match on a session's own lists after a create the version was not known for: the ids to switch to, each
     * null when what the server selected already matches (or nothing does).
     */
    fun matchOnSession(carry: Choice?, audioTracks: List<AudioTrack>, subtitleTracks: List<SubtitleTrack>, playingLanguage: String? = null, readLanguage: String? = null, autoForced: Boolean = true): Ids {
        val selectedAudio = audioTracks.firstOrNull { it.selected } ?: audioTracks.firstOrNull()
        val matched = carry?.audio?.let { matchAudio(it, audioTracks) }
        val language = matched?.language ?: (if (carry?.audio != null) null else languageKey(playingLanguage)) ?: selectedAudio?.language
        val subtitle = if (carry != null && (carry.subtitle != null || carry.off)) matchSubtitle(carry.subtitle, carry.off, subtitleTracks, language, readLanguage, autoForced) else null
        val selectedSubtitle = subtitleTracks.firstOrNull { it.selected }?.id ?: OFF
        return Ids(
            audioIndex = matched?.index?.takeIf { it != selectedAudio?.index },
            subtitleId = subtitle?.takeIf { it != selectedSubtitle },
        )
    }
}
