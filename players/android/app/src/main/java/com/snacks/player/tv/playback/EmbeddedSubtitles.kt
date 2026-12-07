package com.snacks.player.tv.playback

import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.util.UnstableApi
import androidx.media3.common.util.Util
import com.snacks.player.tv.api.SessionSubtitleTrack

/**
 * On Direct Play the player reads the original file, so a subtitle track inside it is shown from the file itself (text,
 * and PGS as bitmap cues), with no server work and no wait, as Plex's and Jellyfin's TV apps do. The server names an
 * embedded track `e{streamIndex}` (its ffprobe stream index); the player lists the file's subtitle tracks in the file's
 * order. So the k-th of the server's embedded tracks by stream index is the player's k-th text track, checked against
 * its language, codec and forced flag. When the lists differ in length or any pair disagrees, nothing is matched (the
 * order can't be trusted): the app then falls back to the server's WebVTT for text and to burning in for an image track.
 */
object EmbeddedSubtitles {

    private val EMBEDDED_ID = Regex("^e(\\d+)$")

    /** The ffprobe stream index of an embedded track's id (`e3` → 3); null for a separate subtitle file. */
    fun streamIndex(id: String): Int? = EMBEDDED_ID.matchEntire(id)?.groupValues?.get(1)?.toIntOrNull()

    /**
     * The player's text track for each of the server's embedded tracks: server track id → index into [formats] (the
     * player's text tracks, in its order, one format each). Empty when the match isn't certain. Pure.
     */
    @OptIn(UnstableApi::class)
    fun match(tracks: List<SessionSubtitleTrack>, formats: List<Format>): Map<String, Int> {
        val embedded = tracks.mapNotNull { track -> streamIndex(track.id)?.let { it to track } }.sortedBy { it.first }.map { it.second }
        if (embedded.isEmpty() || embedded.size != formats.size) return emptyMap()
        val pairs = embedded.zip(formats)
        if (pairs.any { (track, format) -> !agrees(track, format) }) return emptyMap()
        return embedded.mapIndexed { index, track -> track.id to index }.toMap()
    }

    @OptIn(UnstableApi::class)
    private fun agrees(track: SessionSubtitleTrack, format: Format): Boolean {
        val language = track.language?.takeIf { it.isNotBlank() && it != "und" }?.let(Util::normalizeLanguageCode)
        val theirs = format.language?.takeIf { it.isNotBlank() && it != "und" }?.let(Util::normalizeLanguageCode)
        if (language != theirs) return false
        if (track.forced != (format.selectionFlags and C.SELECTION_FLAG_FORCED != 0)) return false
        // The file's own format: a text track parsed while the file is read keeps it in its codecs.
        val mime = if (format.sampleMimeType == MimeTypes.APPLICATION_MEDIA3_CUES) format.codecs else format.sampleMimeType
        val expected = mimeOf(track.codec) ?: return false
        return mime == expected
    }

    /** The player's MIME type for an ffprobe subtitle codec name; null when it is not one the player reads. */
    fun mimeOf(codec: String?): String? = when (codec?.lowercase()) {
        "subrip", "srt" -> MimeTypes.APPLICATION_SUBRIP
        "ass", "ssa" -> MimeTypes.TEXT_SSA
        "webvtt" -> MimeTypes.TEXT_VTT
        "mov_text" -> MimeTypes.APPLICATION_TX3G
        "hdmv_pgs_subtitle", "pgs" -> MimeTypes.APPLICATION_PGS
        "dvd_subtitle", "vobsub" -> MimeTypes.APPLICATION_VOBSUB
        "dvb_subtitle" -> MimeTypes.APPLICATION_DVBSUBS
        else -> null
    }
}
