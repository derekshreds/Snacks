package com.snacks.player.tv.playback

import android.content.Context
import android.hardware.display.DisplayManager
import android.media.AudioManager
import android.media.MediaCodecList
import android.view.Display
import androidx.annotation.OptIn
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.audio.AudioCapabilities

/**
 * Reads the TV's real capabilities: video decoders and their profile/levels (MediaCodecList, the Dolby Vision decoder
 * included), the display's HDR types and physical modes, and the most channels an audio output reports. Nothing is
 * hard-coded per device.
 */
object CapabilityProbe {

    private val VIDEO_MIMES = mapOf(
        "video/avc" to "h264",
        "video/hevc" to "hevc",
        "video/av01" to "av1",
        "video/x-vnd.on2.vp9" to "vp9",
        "video/dolby-vision" to DeviceProfileBuilder.DOLBY_VISION,
    )

    private val AUDIO_MIMES = mapOf(
        "audio/mp4a-latm" to "aac",
        "audio/mpeg" to "mp3",
        "audio/opus" to "opus",
        "audio/flac" to "flac",
        "audio/vorbis" to "vorbis",
        "audio/ac3" to "ac3",
        "audio/eac3" to "eac3",
        "audio/ac4" to "ac4",
        "audio/vnd.dts" to "dts",
        "audio/true-hd" to "truehd",
    )

    /** ExoPlayer passthrough encodings (to a receiver or soundbar that decodes them) → server audio codec names. */
    @OptIn(UnstableApi::class)
    private val PASSTHROUGH = mapOf(
        C.ENCODING_AC3 to "ac3",
        C.ENCODING_E_AC3 to "eac3",
        C.ENCODING_E_AC3_JOC to "eac3",
        C.ENCODING_AC4 to "ac4",
        C.ENCODING_DTS to "dts",
        C.ENCODING_DTS_HD to "dts",
        C.ENCODING_DOLBY_TRUEHD to "truehd",
    )

    /**
     * Audio the current output takes as a bitstream, for ExoPlayer to pass through undecoded. Read for every session (not
     * cached): a receiver can be switched off or another output chosen between two films.
     */
    @OptIn(UnstableApi::class)
    fun passthroughAudio(context: Context): Set<String> = runCatching {
        val caps = AudioCapabilities.getCapabilities(context.applicationContext, AudioAttributes.DEFAULT, null)
        PASSTHROUGH.filterKeys { caps.supportsEncoding(it) }.values.toSet()
    }.getOrDefault(emptySet())

    @Volatile private var cached: DeviceCapabilities? = null

    fun capabilities(context: Context): DeviceCapabilities = cached ?: probe(context.applicationContext).also { cached = it }

    private fun probe(context: Context): DeviceCapabilities {
        val decoders = runCatching { MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.filter { !it.isEncoder } }.getOrDefault(emptyList())

        val video = mutableListOf<VideoDecoder>()
        val audio = mutableSetOf<String>()
        for (info in decoders) {
            for (type in info.supportedTypes) {
                val mime = type.lowercase()
                VIDEO_MIMES[mime]?.let { codec ->
                    val caps = runCatching { info.getCapabilitiesForType(type) }.getOrNull() ?: return@let
                    val levels = caps.profileLevels.map { ProfileLevel(it.profile, it.level) }
                    val uhd = runCatching { caps.videoCapabilities?.isSizeSupported(3840, 2160) == true }.getOrDefault(false)
                    video += VideoDecoder(codec, levels, uhd)
                }
                AUDIO_MIMES[mime]?.let { audio += it }
            }
        }

        val display = runCatching { context.getSystemService(DisplayManager::class.java)?.getDisplay(Display.DEFAULT_DISPLAY) }.getOrNull()
        @Suppress("DEPRECATION")
        val hdr = runCatching { display?.hdrCapabilities?.supportedHdrTypes?.toSet() }.getOrNull() ?: emptySet()
        val tallest = runCatching { display?.supportedModes?.maxOfOrNull { it.physicalHeight } }.getOrNull()

        val audioManager = context.getSystemService(AudioManager::class.java)
        val channels = runCatching {
            audioManager?.getDevices(AudioManager.GET_DEVICES_OUTPUTS)?.flatMap { it.channelCounts.toList() }?.maxOrNull()
        }.getOrNull() ?: 0

        return DeviceCapabilities(video, audio, hdr, channels, tallest)
    }
}
