package com.snacks.player.tv.playback

/**
 * Which of the player's audio tracks is the session's chosen one. Pure: unit-tested.
 *
 * In Direct Play the player reads the file itself, so its audio tracks are the file's, in file order: the same order the
 * server lists them in (`audioTracks`, by ffprobe stream index). The chosen track is the one at the same position, as long as
 * its language agrees (two English tracks of the same channels, a film and its commentary, are told apart only this way).
 * Otherwise (an HLS session's renditions, or a file whose track count or languages disagree) the player's track of its
 * language nearest in channels.
 */
object AudioTrackMatch {

    /** An audio track as the server lists it: its ffprobe stream index, language (as the player writes it) and channels. */
    data class Listed(val index: Int, val language: String?, val channels: Int)

    /** An audio track as the player reads it, in the player's order. */
    data class Candidate(val language: String?, val channels: Int)

    /**
     * The position in [candidates] of the session's audio track [wantedIndex] (a [Listed.index] of [listed]), or null when
     * none fits. [directPlay]: the candidates are the file's own tracks.
     */
    fun pick(listed: List<Listed>, wantedIndex: Int, candidates: List<Candidate>, directPlay: Boolean): Int? {
        val wanted = listed.firstOrNull { it.index == wantedIndex } ?: return null
        if (directPlay && listed.size == candidates.size) {
            val ordinal = listed.sortedBy { it.index }.indexOf(wanted)
            val there = candidates[ordinal]
            if (wanted.language == null || there.language == null || there.language == wanted.language) return ordinal
        }
        return candidates.indices
            .filter { candidates[it].language == wanted.language }
            .minByOrNull { kotlin.math.abs(candidates[it].channels - wanted.channels) }
    }
}
