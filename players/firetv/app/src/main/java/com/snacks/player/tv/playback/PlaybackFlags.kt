package com.snacks.player.tv.playback

/**
 * Test-build playback switches set from the launch intent. `mute` (debug and bench builds, [com.snacks.player.tv.TestBuild];
 * never release) starts every player at volume 0, so automated checks on a TV someone may be watching are silent:
 * `adb shell am start -n com.snacks.player.tv/.MainActivity --ez mute true`.
 * The flag is sticky for the process: a later launch without the extra keeps it; `--ez mute false` clears it.
 */
object PlaybackFlags {

    const val EXTRA_MUTE = "mute"

    @Volatile var muted: Boolean = false
        private set

    /** The decision itself (pure): only a test build (debug or bench) honours the extra. */
    fun muteFor(testBuild: Boolean, extraPresent: Boolean, extraValue: Boolean, current: Boolean): Boolean = when {
        !testBuild -> false
        extraPresent -> extraValue
        else -> current
    }

    fun apply(testBuild: Boolean, extraPresent: Boolean, extraValue: Boolean) {
        muted = muteFor(testBuild, extraPresent, extraValue, muted)
    }
}
