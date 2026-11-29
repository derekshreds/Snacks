package com.snacks.player.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

/** Nothing leaves the app except through LeaveApp, and LeaveApp never lets a test run leave it. */
class LeaveAppTest {

    @Test
    fun aKeyThatWentDownBeforeTheScreenChangedGoesNoFurtherUntilItIsLetGo() {
        val keys = KeysAcrossScreens()
        val right = 22
        // A press and its repeats on the same screen: through.
        assertTrue(keys.passes(down = true, keyCode = right, repeatCount = 0, screen = 1))
        assertTrue(keys.passes(down = true, keyCode = right, repeatCount = 1, screen = 1))
        // The screen changes while it is held: its repeats and its release stop.
        assertFalse(keys.passes(down = true, keyCode = right, repeatCount = 2, screen = 2))
        assertFalse(keys.passes(down = true, keyCode = right, repeatCount = 9, screen = 2))
        assertFalse(keys.passes(down = false, keyCode = right, repeatCount = 0, screen = 2))
        // The next press, on the new screen: through, repeats and release too.
        assertTrue(keys.passes(down = true, keyCode = right, repeatCount = 0, screen = 2))
        assertTrue(keys.passes(down = true, keyCode = right, repeatCount = 1, screen = 2))
        assertTrue(keys.passes(down = false, keyCode = right, repeatCount = 0, screen = 2))
        // Every key on its own: Select pressed before a change is stopped; Back pressed after it is not.
        assertTrue(keys.passes(down = true, keyCode = 23, repeatCount = 0, screen = 2))
        assertTrue(keys.passes(down = true, keyCode = 4, repeatCount = 0, screen = 3))
        assertFalse("Select's release after the change", keys.passes(down = false, keyCode = 23, repeatCount = 0, screen = 3))
        assertTrue("Back's release", keys.passes(down = false, keyCode = 4, repeatCount = 0, screen = 3))
        // A release with no press seen (the press went to another app): through, as before.
        assertTrue(keys.passes(down = false, keyCode = 66, repeatCount = 0, screen = 3))
    }

    @Test
    fun aTestRunNeverLeavesTheApp() {
        assertFalse(LeaveApp.allowed(testRun = true, targetPackage = "com.amazon.firetv.youtube", ownPackage = "com.snacks.player.tv"))
        assertTrue(LeaveApp.allowed(testRun = false, targetPackage = "com.amazon.firetv.youtube", ownPackage = "com.snacks.player.tv"))
        assertFalse("no explicit app (a chooser or a browser could answer)", LeaveApp.allowed(false, null, "com.snacks.player.tv"))
        assertFalse(LeaveApp.allowed(false, "com.snacks.player.tv", "com.snacks.player.tv"))
    }

    @Test
    fun theTestExtraMarksTheProcessForGoodAndOnlyInATestBuild() {
        LeaveApp.noteLaunch(testBuild = false, testExtraPresent = true)
        val before = LeaveApp.testRunSeen
        LeaveApp.noteLaunch(testBuild = true, testExtraPresent = true)
        assertTrue(LeaveApp.testRunSeen)
        LeaveApp.noteLaunch(testBuild = true, testExtraPresent = false)
        assertTrue("a later launch without the extra does not clear it", LeaveApp.testRunSeen)
        assertFalse("a release build never marks it", before)
    }

    @Test
    fun aBenchBuildRunWithTheTestExtraNeverLeavesTheAppAndAReleaseBuildIgnoresTheExtra() {
        // A bench build (PERF, not debuggable) launched with `--ez mute true`: a test run, so Trailer never opens YouTube.
        val bench = LeaveApp.testRunFor(TestBuild.of(debug = false, perf = true), testExtraPresent = true, current = false)
        assertTrue(bench)
        assertFalse(LeaveApp.allowed(testRun = bench, targetPackage = "com.amazon.firetv.youtube", ownPackage = "com.snacks.player.tv"))
        assertTrue("for good", LeaveApp.testRunFor(TestBuild.of(debug = false, perf = true), testExtraPresent = false, current = bench))
        // Release: the extra means nothing; Trailer opens YouTube as it should.
        val release = LeaveApp.testRunFor(TestBuild.of(debug = false, perf = false), testExtraPresent = true, current = false)
        assertFalse(release)
        assertTrue(LeaveApp.allowed(testRun = release, targetPackage = "com.amazon.firetv.youtube", ownPackage = "com.snacks.player.tv"))
    }

    @Test
    fun aHeldSelectGoesNoFurtherThanItsFirstRepeat() {
        // The press and its first repeat (a card's long press) reach the screen; later repeats stop at the activity; the
        // release always does.
        assertTrue(SelectRepeats.passes(down = true, repeatCount = 0))
        assertTrue(SelectRepeats.passes(down = true, repeatCount = 1))
        (2..40).forEach { assertFalse("repeat $it", SelectRepeats.passes(down = true, repeatCount = it)) }
        assertTrue(SelectRepeats.passes(down = false, repeatCount = 0))
    }

    @Test
    fun aSelectAfterTheResumeOpensOnceAndOnlyOnce() {
        val gate = LeaveApp.SelectGate()
        gate.onResume(1_000)
        gate.onSelectKey(down = true, repeatCount = 0, downTimeMs = 2_000, eventTimeMs = 2_000)
        gate.onSelectKey(down = false, repeatCount = 0, downTimeMs = 2_000, eventTimeMs = 2_080)
        assertTrue(gate.consume(2_090))
        assertFalse("the same Select never opens twice (recomposition, a second onClick)", gate.consume(2_100))
    }

    @Test
    fun comingBackToTheAppDoesNotOpenAgain() {
        val gate = LeaveApp.SelectGate()
        gate.onResume(1_000)
        gate.onSelectKey(true, 0, 2_000, 2_000)
        gate.onSelectKey(false, 0, 2_000, 2_080)
        assertTrue(gate.consume(2_090))
        // Back from YouTube: the activity resumes; a stray key-up (its key-down before the resume) reaches the button.
        gate.onResume(120_000)
        gate.onSelectKey(false, 0, 2_000, 120_600)
        assertFalse("a resume after an external launch does not launch again", gate.consume(120_600))
        gate.onSelectKey(true, 0, 119_000, 119_000)
        gate.onSelectKey(false, 0, 119_000, 120_700)
        assertFalse("a key-down from before the resume does not count", gate.consume(120_700))
    }

    @Test
    fun noKeyOrAnOldSelectOpensNothing() {
        val gate = LeaveApp.SelectGate()
        gate.onResume(0)
        assertFalse("a recomposition or configuration change with no Select", gate.consume(5_000))
        gate.onSelectKey(false, 0, 4_000, 4_050)
        assertFalse("a key-up without its key-down", gate.consume(4_060))
        gate.onSelectKey(true, 0, 5_000, 5_000)
        gate.onSelectKey(false, 0, 5_000, 5_050)
        assertFalse("a Select older than the window", gate.consume(5_050 + LeaveApp.SelectGate.WINDOW_MS + 1))
    }

    /** A source scan: every start of something outside the app is in LeaveApp.kt and nowhere else. */
    @Test
    fun noOtherCodeStartsAnotherApp() {
        val root = listOf(File("src/main/java"), File("app/src/main/java")).first { it.isDirectory }
        val starts = Regex("""\b(startActivit(y|ies|yForResult|yIfNeeded)|startService|startForegroundService|sendBroadcast|bindService)\s*\(""")
        val offenders = root.walkTopDown().filter { it.isFile && it.extension == "kt" && it.name != "LeaveApp.kt" }
            .flatMap { file -> file.readLines().mapIndexedNotNull { i, line -> if (starts.containsMatchIn(line)) "${file.name}:${i + 1}: ${line.trim()}" else null } }
            .toList()
        assertEquals("start other apps only through LeaveApp.start", emptyList<String>(), offenders)
        assertTrue("the scan found the gate itself", File(root, "com/snacks/player/tv/LeaveApp.kt").readText().contains("context.startActivity(intent)"))
    }
}
