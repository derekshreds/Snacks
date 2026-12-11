package com.snacks.player.tv.playback

/**
 * Matches the session's audio tracks (the server's list) with the player's, both ways. Pure: unit-tested.
 *
 * In Direct Play the player reads the file itself, so its audio tracks are the file's, in file order: the same order the
 * server lists them in (`audioTracks`, by ffprobe stream index). A track is matched by its place, as long as its language
 * agrees (two English 5.1 tracks — a film and its commentary, or AC-3 and E-AC-3 — are told apart only this way).
 * Otherwise (an HLS session's renditions, or a file whose track count or languages disagree) by language, then codec, then
 * the nearest channels.
 */
object AudioTrackMatch {

    /** An audio track as the server lists it: its ffprobe stream index, language (as the player writes it), channels, codec. */
    data class Listed(val index: Int, val language: String?, val channels: Int, val codec: String? = null)

    /** An audio track as the player reads it, in the player's order (codec: the server's name, [codecOf]). */
    data class Candidate(val language: String?, val channels: Int, val codec: String? = null)

    /** The server's codec name of a player audio MIME type, or null for one the server has no name for here. */
    fun codecOf(mime: String?): String? = when (mime) {
        "audio/ac3" -> "ac3"
        "audio/eac3", "audio/eac3-joc" -> "eac3"
        "audio/mp4a-latm" -> "aac"
        "audio/true-hd" -> "truehd"
        "audio/vnd.dts", "audio/vnd.dts.hd" -> "dts"
        "audio/flac" -> "flac"
        "audio/opus" -> "opus"
        "audio/mpeg" -> "mp3"
        else -> null
    }

    /**
     * The position in [candidates] of the session's audio track [wantedIndex] (a [Listed.index] of [listed]), or null when
     * none fits. [directPlay]: the candidates are the file's own tracks.
     */
    fun pick(listed: List<Listed>, wantedIndex: Int, candidates: List<Candidate>, directPlay: Boolean): Int? {
        val wanted = listed.firstOrNull { it.index == wantedIndex } ?: return null
        if (directPlay && listed.size == candidates.size) {
            val ordinal = listed.sortedBy { it.index }.indexOf(wanted)
            if (agrees(wanted.language, candidates[ordinal].language)) return ordinal
        }
        return candidates.indices
            .filter { candidates[it].language == wanted.language }
            .minWithOrNull(compareBy({ codecRank(wanted.codec, candidates[it].codec) }, { kotlin.math.abs(candidates[it].channels - wanted.channels) }))
    }

    /**
     * The server's track for the player's audio track at [position] in [candidates] (the viewer's choice in the player's
     * menu, described for the next title; the track playing, named in a PATCH), or null when none fits. [directPlay]: the
     * candidates are the file's own tracks. [current]: the session's own selected track, which wins a tie (two renditions
     * that look the same: the one the server sends is the one playing).
     */
    fun listedFor(listed: List<Listed>, candidates: List<Candidate>, position: Int, directPlay: Boolean, current: Int? = null): Listed? {
        val chosen = candidates.getOrNull(position) ?: return null
        if (directPlay && listed.size == candidates.size) {
            val there = listed.sortedBy { it.index }[position]
            if (agrees(there.language, chosen.language)) return there
        }
        return listed.filter { it.language == chosen.language }
            .minWithOrNull(compareBy({ codecRank(it.codec, chosen.codec) }, { kotlin.math.abs(it.channels - chosen.channels) }, { if (it.index == current) 0 else 1 }))
    }

    private fun agrees(a: String?, b: String?): Boolean = a == null || b == null || a == b

    /** 0 when both codecs are known and the same: a tie-breaker between tracks of one language. */
    private fun codecRank(a: String?, b: String?): Int = if (a != null && a == b) 0 else 1
}
