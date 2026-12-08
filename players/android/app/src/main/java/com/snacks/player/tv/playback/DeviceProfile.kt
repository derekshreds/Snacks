package com.snacks.player.tv.playback

import com.snacks.player.tv.api.DeviceProfileWire
import com.snacks.player.tv.api.DirectPlayWire
import com.snacks.player.tv.api.MseVideoCodecWire
import com.snacks.player.tv.api.MseWire

/** One profile/level pair a decoder reports (MediaCodecInfo.CodecProfileLevel values). */
data class ProfileLevel(val profile: Int, val level: Int)

/**
 * A video decoder as probed: the server's codec name ([DeviceProfileBuilder.DOLBY_VISION] for a `video/dolby-vision`
 * decoder), its profile/levels and whether it decodes 3840×2160.
 */
data class VideoDecoder(val codec: String, val profileLevels: List<ProfileLevel>, val decodes2160p: Boolean)

/** What the TV really has, read once from MediaCodecList, the display and the audio outputs (see [CapabilityProbe]). */
data class DeviceCapabilities(
    val videoDecoders: List<VideoDecoder>,
    /** Server audio codec names with a decoder (aac, mp3, opus, flac, vorbis, ac3, eac3 …). */
    val audioCodecs: Set<String>,
    /** Display.HdrCapabilities types (1 Dolby Vision, 2 HDR10, 3 HLG, 4 HDR10+). */
    val hdrTypes: Set<Int>,
    /** Most channels an audio output reports (0 = unknown). */
    val maxOutputChannels: Int,
    /** Tallest physical display mode, or null when unknown. */
    val displayMaxHeight: Int?,
)

/**
 * The `profile` of `POST /playback/sessions` from real device capabilities. Pure: unit-tested.
 * The server's shape (Snacks MediaServer/Playback/Decisions/DeviceProfile.cs) is browser-worded: `directPlay` is what
 * plays as a file, `mse` what plays through HLS (fMP4). For ExoPlayer both are its MediaCodec decoders. Names must match
 * `[a-z0-9]{1,16}` and every list holds at most 16 entries, or the session create answers 400.
 */
object DeviceProfileBuilder {

    // Display.HdrCapabilities.HDR_TYPE_*
    const val HDR_TYPE_DOLBY_VISION = 1
    const val HDR_TYPE_HDR10 = 2
    const val HDR_TYPE_HLG = 3
    const val HDR_TYPE_HDR10_PLUS = 4

    // MediaCodecInfo.CodecProfileLevel values used below.
    private const val HEVC_MAIN10 = 0x2
    private const val HEVC_MAIN10_HDR10 = 0x1000
    private const val HEVC_MAIN10_HDR10_PLUS = 0x2000
    private const val AV1_MAIN10 = 0x2
    private const val AV1_MAIN10_HDR10 = 0x1000
    private const val AV1_MAIN10_HDR10_PLUS = 0x2000
    private val VP9_TEN_BIT = setOf(0x4, 0x8, 0x1000, 0x2000, 0x4000, 0x8000)

    /** The codec name [CapabilityProbe] gives a `video/dolby-vision` decoder (never sent as a codec, only its profiles). */
    const val DOLBY_VISION = "dolbyvision"

    /** MediaCodecInfo.CodecProfileLevel.DolbyVisionProfile* is one bit per profile: DvavPer (0x1) = 0 … Dvav110 (0x400) = 10. */
    private const val DOLBY_VISION_HIGHEST_BIT = 0x400

    /** ExoPlayer's own extractors read these containers whatever the platform. */
    val CONTAINERS = listOf("mp4", "mov", "matroska", "webm")

    private val VIDEO_ORDER = listOf("h264", "hevc", "av1", "vp9")
    private val AUDIO_ORDER = listOf("aac", "mp3", "opus", "flac", "vorbis", "ac3", "eac3", "ac4", "dts", "truehd")
    private val NAME = Regex("^[a-z0-9]{1,16}$")
    private const val MAX_LIST = 16

    /** MediaCodecInfo.CodecProfileLevel.AVCLevel* → H.264 `level_idc` (52 = 5.2), or null for an unknown constant. */
    fun avcLevelIdc(level: Int): Int? = when (level) {
        0x1 -> 10
        0x2 -> 9   // level 1b
        0x4 -> 11
        0x8 -> 12
        0x10 -> 13
        0x20 -> 20
        0x40 -> 21
        0x80 -> 22
        0x100 -> 30
        0x200 -> 31
        0x400 -> 32
        0x800 -> 40
        0x1000 -> 41
        0x2000 -> 42
        0x4000 -> 50
        0x8000 -> 51
        0x10000 -> 52
        0x20000 -> 60
        0x40000 -> 61
        0x80000 -> 62
        else -> null
    }

    /** Highest bit depth a decoder of [codec] reports through its profiles (8 when it names no 10-bit profile). */
    fun maxBitDepth(codec: String, profiles: Collection<Int>): Int = when (codec) {
        "hevc" -> if (profiles.any { it == HEVC_MAIN10 || it == HEVC_MAIN10_HDR10 || it == HEVC_MAIN10_HDR10_PLUS }) 10 else 8
        "av1" -> if (profiles.any { it == AV1_MAIN10 || it == AV1_MAIN10_HDR10 || it == AV1_MAIN10_HDR10_PLUS }) 10 else 8
        "vp9" -> if (profiles.any { it in VP9_TEN_BIT }) 10 else 8
        else -> 8
    }

    /** The Dolby Vision profile number of a MediaCodecInfo.CodecProfileLevel.DolbyVisionProfile* constant, or null. */
    fun dolbyVisionProfile(constant: Int): Int? =
        if (constant > 0 && constant <= DOLBY_VISION_HIGHEST_BIT && constant and (constant - 1) == 0) Integer.numberOfTrailingZeros(constant) else null

    /** Output channels as the server counts them: 8, 6 or 2 (unknown → stereo). */
    fun channelClass(channels: Int): Int = when {
        channels >= 8 -> 8
        channels >= 6 -> 6
        else -> 2
    }

    /**
     * The session profile. [passthrough] is the audio the current output takes undecoded (to a receiver or soundbar,
     * [CapabilityProbe.passthroughAudio]); ExoPlayer plays those as well as what a decoder handles.
     */
    fun build(caps: DeviceCapabilities, passthrough: Set<String> = emptySet()): DeviceProfileWire {
        val byCodec = caps.videoDecoders.filter { it.codec in VIDEO_ORDER }.groupBy { it.codec }
        val videoCodecs = VIDEO_ORDER.filter { byCodec.containsKey(it) }

        val mseVideo = videoCodecs.map { codec ->
            val decoders = byCodec.getValue(codec)
            val profiles = decoders.flatMap { d -> d.profileLevels.map { it.profile } }
            if (codec == "h264") {
                val level = decoders.flatMap { d -> d.profileLevels.mapNotNull { avcLevelIdc(it.level) } }.maxOrNull()
                MseVideoCodecWire(codec = codec, maxLevel = level)
            } else {
                MseVideoCodecWire(codec = codec, maxBitDepth = maxBitDepth(codec, profiles))
            }
        }

        val audio = clean(AUDIO_ORDER.filter { it in caps.audioCodecs || it in passthrough })

        // Dolby Vision where the display shows it and a Dolby Vision decoder names the profile: the server keeps those
        // profiles' Dolby Vision (Direct Play, or a copy with its record) instead of sending the base layer.
        val dolbyVision = if (HDR_TYPE_DOLBY_VISION !in caps.hdrTypes) emptyList() else
            caps.videoDecoders.filter { it.codec == DOLBY_VISION }
                .flatMap { d -> d.profileLevels.mapNotNull { dolbyVisionProfile(it.profile) } }
                .distinct().sorted().take(MAX_LIST)

        // HDR only where it can be shown: an HDR display and a 10-bit HEVC decoder (the server's HDR ladders are HEVC Main10).
        val hevc10 = mseVideo.any { it.codec == "hevc" && (it.maxBitDepth ?: 8) >= 10 }
        val hdr = if (!hevc10) emptyList() else buildList {
            if (HDR_TYPE_HDR10 in caps.hdrTypes) add("hdr10")
            if (HDR_TYPE_HLG in caps.hdrTypes) add("hlg")
            if (HDR_TYPE_HDR10_PLUS in caps.hdrTypes) add("hdr10plus")
        }

        // 4K when a decoder that plays it decodes 2160p and the panel has a 2160p mode (the UI itself runs at 1080p).
        val uhdDecoder = caps.videoDecoders.any { (it.codec == "hevc" || it.codec == "h264") && it.decodes2160p }
        val uhdPanel = caps.displayMaxHeight == null || caps.displayMaxHeight >= 2160
        val (maxWidth, maxHeight) = if (uhdDecoder && uhdPanel) 3840 to 2160 else 1920 to 1080

        return DeviceProfileWire(
            directPlay = DirectPlayWire(
                containers = clean(CONTAINERS),
                videoCodecs = clean(videoCodecs),
                audioCodecs = audio,
            ),
            mse = MseWire(videoCodecs = mseVideo.take(MAX_LIST), audioCodecs = audio),
            hdr = clean(hdr),
            maxWidth = maxWidth,
            maxHeight = maxHeight,
            maxAudioChannels = channelClass(caps.maxOutputChannels),
            // ExoPlayer plays any audio track of a file: a non-default one Direct Plays (no HLS, no conversion), and the
            // player selects the session's track by its place in the file (AudioTrackMatch; the server lists them in file
            // order, as ExoPlayer reads them).
            audioTrackSwitching = true,
            dolbyVision = dolbyVision,
            // Every list above comes from MediaCodecList and the audio output, not from a browser's guesses.
            exactCodecs = true,
        )
    }

    /** Lower-case, valid names only, no repeats, at most 16. */
    private fun clean(names: List<String>): List<String> =
        names.map { it.lowercase() }.filter { NAME.matches(it) }.distinct().take(MAX_LIST)
}
