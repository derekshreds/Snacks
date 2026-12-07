package com.snacks.player.tv

import com.snacks.player.tv.playback.SurroundBypass
import com.snacks.player.tv.playback.SurroundBypass.Effect
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.UUID

/** Music switches the TV's virtual surround off while it plays, and puts it back as it was once it stops sounding. */
class SurroundBypassTest {

    private class FakeEffect(val effect: Effect, var on: Boolean, val grantsControl: Boolean = true) {
        var open = 0
        val switches = mutableListOf<Boolean>()
    }

    private class FakeMix(vararg effects: FakeEffect) : SurroundBypass.OutputMix {
        val all = effects.toList()
        var openable = true
        override fun effects() = all.map { it.effect }
        override fun open(effect: Effect): SurroundBypass.Handle? {
            if (!openable) return null
            val fake = all.first { it.effect == effect }
            fake.open += 1
            return object : SurroundBypass.Handle {
                override val hasControl get() = fake.grantsControl
                override val enabled get() = fake.on
                override fun setEnabled(on: Boolean) {
                    if (!fake.grantsControl) return
                    fake.on = on
                    fake.switches += on
                }
                override fun release() { fake.open -= 1 }
            }
        }
    }

    private class FakeMarker : SurroundBypass.Marker {
        override var pending = false
    }

    /** A clock moved by hand. */
    private class FakeClock : SurroundBypass.Scheduler {
        var now = 0L
        private val tasks = mutableListOf<Pair<Long, () -> Unit>>()
        override fun after(delayMs: Long, block: () -> Unit): () -> Unit {
            val task = now + delayMs to block
            tasks += task
            return { tasks.remove(task) }
        }
        fun advance(ms: Long) {
            now += ms
            val due = tasks.filter { it.first <= now }
            tasks.removeAll(due)
            due.forEach { it.second() }
        }
    }

    private fun effect(name: String) = FakeEffect(Effect(UUID.randomUUID(), UUID.randomUUID(), name), on = true)

    @Test
    fun onlyTheVirtualSurroundIsMatched() {
        assertTrue(SurroundBypass.isVirtualSurround("DTS Virtual:x"))
        assertTrue(SurroundBypass.isVirtualSurround("DTS Virtual:X"))
        assertTrue(SurroundBypass.isVirtualSurround("DTS VirtualX"))
        assertFalse(SurroundBypass.isVirtualSurround("mtk tone"))
        assertFalse(SurroundBypass.isVirtualSurround("mtk balance"))
        assertFalse(SurroundBypass.isVirtualSurround("mtk peq"))
        assertFalse(SurroundBypass.isVirtualSurround("Virtualizer"))
    }

    @Test
    fun playingTurnsItOffAtOnceAndItComesBackOnlyOnceTheMusicHasStoppedSounding() {
        val dts = effect("DTS Virtual:x")
        val tone = effect("mtk tone")
        val clock = FakeClock()
        val marker = FakeMarker()
        val bypass = SurroundBypass(FakeMix(dts, tone), marker, clock)

        bypass.follow(true)
        assertFalse("music plays without the virtual surround", dts.on)
        assertTrue("the TV's tone setting stays", tone.on)
        assertEquals(0, tone.open)
        assertTrue(marker.pending)

        bypass.follow(true)
        assertEquals("a second play keeps the one handle", 1, dts.open)

        bypass.follow(false)
        clock.advance(SurroundBypass.RESTORE_DELAY_MS - 1)
        assertFalse("paused: still off while the last of the sound leaves the speakers", dts.on)
        clock.advance(1)
        assertTrue("then back as it was", dts.on)
        assertEquals("control handed back", 0, dts.open)
        assertFalse(marker.pending)
        assertFalse(bypass.engaged)
    }

    @Test
    fun aQuickPauseAndPlayNeverSwitchesItBackOn() {
        val dts = effect("DTS Virtual:x")
        val clock = FakeClock()
        val bypass = SurroundBypass(FakeMix(dts), FakeMarker(), clock)
        bypass.follow(true)
        repeat(5) {
            bypass.follow(false)
            clock.advance(SurroundBypass.RESTORE_DELAY_MS / 2)
            bypass.follow(true)
            clock.advance(SurroundBypass.RESTORE_DELAY_MS)
        }
        assertEquals("switched off once, never on in between", listOf(false), dts.switches)
        bypass.follow(false)
        bypass.follow(false)
        clock.advance(SurroundBypass.RESTORE_DELAY_MS)
        assertEquals(listOf(false, true), dts.switches)
    }

    @Test
    fun anEffectTheViewerHadOffStaysOff() {
        val dts = effect("DTS Virtual:x").apply { on = false }
        val marker = FakeMarker()
        val clock = FakeClock()
        val bypass = SurroundBypass(FakeMix(dts), marker, clock)
        bypass.follow(true)
        assertFalse(dts.on)
        assertFalse("nothing was switched off", marker.pending)
        bypass.follow(false)
        clock.advance(SurroundBypass.RESTORE_DELAY_MS)
        assertFalse("never switched on by us", dts.on)
        assertEquals(emptyList<Boolean>(), dts.switches)
    }

    @Test
    fun withoutControlOrWithoutTheApiNothingChanges() {
        val held = FakeEffect(Effect(UUID.randomUUID(), UUID.randomUUID(), "DTS Virtual:x"), on = true, grantsControl = false)
        val bypass = SurroundBypass(FakeMix(held), FakeMarker(), FakeClock())
        bypass.follow(true)
        assertTrue(held.on)
        assertEquals("a handle without control is released at once", 0, held.open)
        assertFalse(bypass.engaged)

        val dts = effect("DTS Virtual:x")
        val refused = FakeMix(dts).apply { openable = false }
        SurroundBypass(refused, FakeMarker(), FakeClock()).follow(true)
        assertTrue(dts.on)
    }

    @Test
    fun aLaunchAfterTheAppDiedMidSongPutsItBack() {
        val dts = effect("DTS Virtual:x")
        val marker = FakeMarker()
        SurroundBypass(FakeMix(dts), marker, FakeClock()).follow(true) // …and the process dies here
        assertFalse(dts.on)
        dts.open = 0 // the platform frees a dead process's handles

        SurroundBypass(FakeMix(dts), marker, FakeClock()).recover()
        assertTrue(dts.on)
        assertEquals(0, dts.open)
        assertFalse(marker.pending)

        dts.on = false // the viewer turned it off on the TV later: a clean launch leaves it alone
        SurroundBypass(FakeMix(dts), marker, FakeClock()).recover()
        assertFalse(dts.on)
    }
}
