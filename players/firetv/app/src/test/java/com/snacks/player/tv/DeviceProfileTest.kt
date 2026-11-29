package com.snacks.player.tv

import com.snacks.player.tv.api.SnacksJson
import com.snacks.player.tv.api.DeviceProfileWire
import com.snacks.player.tv.playback.DeviceCapabilities
import com.snacks.player.tv.playback.DeviceProfileBuilder
import com.snacks.player.tv.playback.ProfileLevel
import com.snacks.player.tv.playback.VideoDecoder
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class DeviceProfileTest {

    // MediaCodecInfo.CodecProfileLevel values.
    private val avcHigh = 0x8
    private val avcLevel51 = 0x8000
    private val avcLevel52 = 0x10000
    private val hevcMain = 0x1
    private val hevcMain10 = 0x2
    private val hevcLevel51 = 0x10000

    private fun fireTv(hdrTypes: Set<Int> = setOf(1, 2, 3), hevc10: Boolean = true, channels: Int = 2, panel: Int? = 2160) = DeviceCapabilities(
        videoDecoders = listOf(
            VideoDecoder("h264", listOf(ProfileLevel(avcHigh, avcLevel51), ProfileLevel(avcHigh, avcLevel52)), decodes2160p = true),
            VideoDecoder(
                "hevc",
                listOf(ProfileLevel(hevcMain, hevcLevel51)) + if (hevc10) listOf(ProfileLevel(hevcMain10, hevcLevel51)) else emptyList(),
                decodes2160p = true,
            ),
            VideoDecoder("vp9", listOf(ProfileLevel(0x1, 0x100), ProfileLevel(0x4, 0x100)), decodes2160p = true),
            VideoDecoder("av1", listOf(ProfileLevel(0x1, 0x100)), decodes2160p = true),
            VideoDecoder("mpeg2", emptyList(), decodes2160p = false),
        ),
        audioCodecs = setOf("aac", "ac3", "eac3", "ac4", "mp3", "opus", "flac", "vorbis"),
        hdrTypes = hdrTypes,
        maxOutputChannels = channels,
        displayMaxHeight = panel,
    )

    @Test
    fun h264ReportsItsHighestLevelAsLevelIdc() {
        val profile = DeviceProfileBuilder.build(fireTv())
        val h264 = profile.mse.videoCodecs.single { it.codec == "h264" }
        assertEquals(52, h264.maxLevel)
        assertNull(h264.maxBitDepth)
    }

    @Test
    fun levelConstantsMapToLevelIdc() {
        assertEquals(31, DeviceProfileBuilder.avcLevelIdc(0x200))
        assertEquals(41, DeviceProfileBuilder.avcLevelIdc(0x1000))
        assertEquals(62, DeviceProfileBuilder.avcLevelIdc(0x80000))
        assertNull(DeviceProfileBuilder.avcLevelIdc(0x3))
    }

    @Test
    fun tenBitProfilesRaiseTheBitDepth() {
        val profile = DeviceProfileBuilder.build(fireTv())
        assertEquals(10, profile.mse.videoCodecs.single { it.codec == "hevc" }.maxBitDepth)
        assertEquals(10, profile.mse.videoCodecs.single { it.codec == "vp9" }.maxBitDepth)
        assertEquals(8, profile.mse.videoCodecs.single { it.codec == "av1" }.maxBitDepth)
    }

    @Test
    fun hdrComesFromTheDisplayAndDropsDolbyVision() {
        val profile = DeviceProfileBuilder.build(fireTv(hdrTypes = setOf(1, 2, 3, 4)))
        assertEquals(listOf("hdr10", "hlg", "hdr10plus"), profile.hdr)
    }

    @Test
    fun noHdrWithoutATenBitHevcDecoder() {
        val profile = DeviceProfileBuilder.build(fireTv(hdrTypes = setOf(2, 3), hevc10 = false))
        assertTrue(profile.hdr.isEmpty())
    }

    @Test
    fun noHdrOnAnSdrDisplay() {
        assertTrue(DeviceProfileBuilder.build(fireTv(hdrTypes = emptySet())).hdr.isEmpty())
    }

    @Test
    fun fourKNeedsADecoderAndAPanelThatShowIt() {
        val uhd = DeviceProfileBuilder.build(fireTv(panel = 2160))
        assertEquals(3840, uhd.maxWidth)
        assertEquals(2160, uhd.maxHeight)
        val hd = DeviceProfileBuilder.build(fireTv(panel = 1080))
        assertEquals(1920, hd.maxWidth)
        assertEquals(1080, hd.maxHeight)
    }

    @Test
    fun outputChannelsAreClassedAsTheServerCountsThem() {
        assertEquals(2, DeviceProfileBuilder.channelClass(0))
        assertEquals(2, DeviceProfileBuilder.channelClass(2))
        assertEquals(6, DeviceProfileBuilder.channelClass(6))
        assertEquals(8, DeviceProfileBuilder.channelClass(12))
        assertEquals(6, DeviceProfileBuilder.build(fireTv(channels = 6)).maxAudioChannels)
    }

    @Test
    fun directPlayListsExoPlayerContainersAndTheDecodersFound() {
        val profile = DeviceProfileBuilder.build(fireTv())
        assertEquals(listOf("mp4", "mov", "matroska", "webm"), profile.directPlay.containers)
        assertEquals(listOf("h264", "hevc", "av1", "vp9"), profile.directPlay.videoCodecs)
        assertTrue("aac" in profile.directPlay.audioCodecs)
        assertTrue("eac3" in profile.mse.audioCodecs)
        assertFalse("mpeg2" in profile.directPlay.videoCodecs)
        assertFalse(profile.audioTrackSwitching)
    }

    @Test
    fun everyNameFitsTheServersGrammarAndListLimit() {
        val profile = DeviceProfileBuilder.build(fireTv())
        val grammar = Regex("^[a-z0-9]{1,16}$")
        val names = profile.directPlay.containers + profile.directPlay.videoCodecs + profile.directPlay.audioCodecs +
            profile.mse.audioCodecs + profile.mse.videoCodecs.map { it.codec } + profile.hdr
        assertTrue(names.all { grammar.matches(it) })
        listOf(profile.directPlay.containers, profile.directPlay.videoCodecs, profile.directPlay.audioCodecs, profile.mse.audioCodecs, profile.hdr)
            .forEach { assertTrue(it.size <= 16) }
        assertTrue(profile.mse.videoCodecs.size <= 16)
    }

    @Test
    fun aDeviceWithNothingStillSendsAValidProfile() {
        val profile = DeviceProfileBuilder.build(DeviceCapabilities(emptyList(), emptySet(), emptySet(), 0, null))
        assertTrue(profile.directPlay.videoCodecs.isEmpty())
        assertEquals(1920, profile.maxWidth)
        assertEquals(2, profile.maxAudioChannels)
    }

    @Test
    fun theWireShapeMatchesTheServersProfile() {
        val json = SnacksJson.encodeToString(DeviceProfileWire.serializer(), DeviceProfileBuilder.build(fireTv()))
        val tree = SnacksJson.parseToJsonElement(json).jsonObject
        assertEquals(setOf("directPlay", "mse", "hdr", "maxWidth", "maxHeight", "maxAudioChannels", "audioTrackSwitching"), tree.keys)
        val h264 = tree["mse"]!!.jsonObject["videoCodecs"]!!.jsonArray.first().jsonObject
        assertEquals("h264", h264["codec"]!!.jsonPrimitive.content)
        assertEquals(52, h264["maxLevel"]!!.jsonPrimitive.content.toInt())
        assertFalse("maxBitDepth" in h264.keys)
    }
}
