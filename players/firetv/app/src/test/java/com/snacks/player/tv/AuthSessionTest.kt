package com.snacks.player.tv

import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.EventStream
import com.snacks.player.tv.api.HttpCore
import com.snacks.player.tv.api.MediaApi
import com.snacks.player.tv.api.newHttpClient
import com.snacks.player.tv.auth.AuthRepository
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test

/** Sign-in, token renewal, 401 recovery, revocation and sign-out against a fake Snacks server (electron/auth.cjs semantics). */
class AuthSessionTest {

    private val fake = FakeSnacks()

    @After
    fun tearDown() = fake.close()

    private fun signedIn(households: Boolean = false, user: Int = 1): Pair<AuthRepository, MemoryStore> {
        fake.householdScoped = households
        fake.signedInUser = user
        if (!households) fake.users = fake.users.filter { it.contains("\"id\":$user,") }
        val (auth, store) = fake.repository()
        runBlocking {
            auth.connect(fake.base)
            auth.signIn(if (user == 1) "adult" else "kid", "correct horse")
        }
        return auth to store
    }

    @Test
    fun aSingleProfileWithoutAPinIsEnteredAtSignIn() {
        val (auth, store) = signedIn()
        assertEquals(1, auth.state.value.active?.id)
        assertEquals("snpa_1", auth.currentAccessToken())
        assertEquals("snpr_device1", store.secret("device.refreshToken"))
        val login = fake.requests("/api/media/v1/auth/login").single().body
        assertTrue(login.contains("\"deviceName\":\"Test TV\"") && login.contains("\"platform\":\"test\""))
    }

    @Test
    fun aHouseholdSignInShowsThePicker() {
        val (auth, _) = signedIn(households = true)
        assertNull(auth.state.value.active)
        assertEquals(listOf(1, 2), auth.state.value.profiles.map { it.id })
    }

    @Test
    fun addProfileOpensTheSignInStepAndBackLeavesThePickerAsItWas() = runBlocking {
        val (auth, _) = signedIn(households = true)
        val before = auth.state.value.profiles
        auth.beginAddAccount()
        assertTrue("the sign-in step shows over the picker", auth.state.value.addingAccount && auth.state.value.signedIn)
        auth.cancelAddAccount()
        assertFalse(auth.state.value.addingAccount)
        assertEquals(before, auth.state.value.profiles)
        auth.beginAddAccount()
        auth.signIn("adult", "correct horse")
        assertFalse("a sign-in ends the step", auth.state.value.addingAccount)
    }

    @Test
    fun switchingProfileRemembersTheOneWatchingForThePicker() = runBlocking {
        val (auth, _) = signedIn()
        val watching = auth.state.value.active
        assertTrue("a profile is active", watching != null)
        auth.leaveProfile()
        assertEquals(null, auth.state.value.active)
        assertEquals("the picker knows who was watching", watching?.id, auth.state.value.previous?.id)
        auth.leaveProfile()
        assertEquals("leaving again keeps it", watching?.id, auth.state.value.previous?.id)
    }

    @Test
    fun theAccessTokenIsRenewedAMinuteBeforeItExpires() = runBlocking {
        val (auth, _) = signedIn()
        assertEquals("snpa_1", auth.accessToken())
        assertTrue(fake.requests("/api/media/v1/auth/token").isEmpty())
        fake.clock += fake.tokenLifetimeMs - 30_000
        assertEquals("snpa_2", auth.accessToken())
        val mint = fake.requests("/api/media/v1/auth/token").single()
        assertTrue(mint.body.contains("\"refreshToken\":\"snpr_device1\"") && mint.body.contains("\"profileId\":1"))
        assertFalse(mint.body.contains("pin") || mint.body.contains("renew"))
    }

    @Test
    fun aRejectedRequestIsRetriedOnceWithAFreshToken() = runBlocking {
        val (auth, _) = signedIn()
        var calls = 0
        fake.home = { seen -> calls++; if (seen.authorization == "Bearer snpa_1") FakeSnacks.json(401, """{"error":"unauthorized","message":"Sign in again."}""") else FakeSnacks.json(200, """{"featured":[],"rows":[]}""") }
        MediaApi(HttpCore(newHttpClient()), auth).home()
        assertEquals(2, calls)
        assertEquals("Bearer snpa_2", fake.requests("/api/media/v1/home").last().authorization)
        assertEquals(1, fake.requests("/api/media/v1/auth/token").size)
    }

    @Test
    fun aSecondRejectionIsNotRetriedAgain() = runBlocking {
        val (auth, _) = signedIn()
        fake.home = { FakeSnacks.json(401, """{"error":"unauthorized","message":"Sign in again."}""") }
        try {
            MediaApi(HttpCore(newHttpClient()), auth).home()
            fail("expected a 401")
        } catch (error: ApiException) {
            assertEquals(401, error.status)
        }
        assertEquals(2, fake.requests("/api/media/v1/home").size)
        assertEquals(1, fake.requests("/api/media/v1/auth/token").size)
    }

    @Test
    fun aRevokedRefreshTokenReturnsToSignIn() = runBlocking {
        val (auth, store) = signedIn()
        fake.tokenAnswers += FakeSnacks.json(401, """{"error":"unauthorized","message":"This device was signed out. Sign in again."}""")
        fake.clock += fake.tokenLifetimeMs
        try {
            auth.accessToken()
            fail("expected a 401")
        } catch (error: ApiException) {
            assertEquals(401, error.status)
        }
        assertFalse(auth.state.value.signedIn)
        assertEquals(AuthRepository.SIGNED_OUT, auth.state.value.notice)
        assertNull(store.secret("device.refreshToken"))
    }

    @Test
    fun aPinProfileIsRenewedWhilePlayingWithoutItsPin() = runBlocking {
        val (auth, _) = signedIn(user = 2)
        assertNull("a PIN profile gets no token at sign-in", auth.state.value.active)
        auth.activate(2, "4321")
        val unlocked = auth.currentAccessToken()!!
        assertTrue(fake.requests("/api/media/v1/auth/token").single().body.contains("\"pin\":\"4321\""))
        auth.playbackActive = true
        fake.clock += fake.tokenLifetimeMs - 30_000
        val renewed = auth.accessToken()
        val renewal = fake.requests("/api/media/v1/auth/token").last()
        assertTrue(renewal.body.contains("\"renew\":true"))
        assertFalse(renewal.body.contains("pin"))
        assertEquals("Bearer $unlocked", renewal.authorization)
        assertTrue(renewed != unlocked)
        assertEquals(2, auth.state.value.active?.id)
    }

    @Test
    fun aRefusedPinRenewalIsNotAskedAgainForTheSameToken() = runBlocking {
        val (auth, _) = signedIn(user = 2)
        auth.activate(2, "4321")
        val unlocked = auth.currentAccessToken()
        auth.playbackActive = true
        fake.clock += fake.tokenLifetimeMs - 30_000
        fake.tokenAnswers += FakeSnacks.json(403, """{"error":"pin_required","message":"Enter the PIN for this profile."}""")
        assertEquals(unlocked, auth.accessToken())
        assertEquals(unlocked, auth.accessToken())
        assertEquals("one PIN entry, one renewal", 2, fake.requests("/api/media/v1/auth/token").size)
    }

    @Test
    fun aStreamTheServerClosesAtOnceIsRetriedEverMoreSlowly() = runBlocking {
        val (auth, _) = signedIn()
        fake.eventStream = ":ok\n\n"
        val events = EventStream(newHttpClient(), auth, CoroutineScope(SupervisorJob() + Dispatchers.IO)) { event, token -> auth.onServerEvent(event, token) }
        events.start()
        delay(4_500)
        events.stop()
        val opened = fake.requests("/api/media/v1/events").size
        assertTrue("reconnects back off (1 s, 2 s, 4 s …): $opened in 4.5 s", opened in 2..3)
    }

    @Test
    fun aPinProfileThatIsNotPlayingAsksForItsPinAgain() = runBlocking {
        val (auth, _) = signedIn(user = 2)
        auth.activate(2, "4321")
        fake.clock += fake.tokenLifetimeMs - 30_000
        assertEquals("still valid: kept", auth.currentAccessToken(), auth.accessToken())
        assertEquals(1, fake.requests("/api/media/v1/auth/token").size)
        fake.clock += 60_000
        try {
            auth.accessToken()
            fail("expected the PIN to be asked again")
        } catch (error: ApiException) {
            assertEquals(401, error.status)
        }
        assertNull(auth.state.value.active)
        assertEquals(AuthRepository.PIN_AGAIN, auth.state.value.notice)
        assertTrue(auth.state.value.signedIn)
    }

    @Test
    fun aRevokedDeviceEventSignsOut() = runBlocking {
        val (auth, _) = signedIn()
        fake.eventStream = ":ok\n\nevent: auth.revoked\ndata: {\"reason\":\"device\"}\n\n"
        val events = EventStream(newHttpClient(), auth, CoroutineScope(SupervisorJob() + Dispatchers.IO)) { event, token -> auth.onServerEvent(event, token) }
        events.start()
        try {
            withTimeout(5_000) { auth.state.first { !it.signedIn } }
        } finally {
            events.stop()
        }
        assertEquals(AuthRepository.SIGNED_OUT, auth.state.value.notice)
        assertEquals("Bearer snpa_1", fake.requests("/api/media/v1/events").first().authorization)
    }

    @Test
    fun aRevokedProfileEventRenewsANoPinProfileSilently() = runBlocking {
        val (auth, _) = signedIn()
        fake.eventStream = ":ok\n\nevent: auth.revoked\ndata: {\"reason\":\"profile\"}\n\n"
        val events = EventStream(newHttpClient(), auth, CoroutineScope(SupervisorJob() + Dispatchers.IO)) { event, token -> auth.onServerEvent(event, token) }
        events.start()
        try {
            withTimeout(5_000) { while (auth.currentAccessToken() == "snpa_1") delay(50) }
        } finally {
            events.stop()
        }
        assertTrue(auth.currentAccessToken()!!.startsWith("snpa_") && auth.currentAccessToken() != "snpa_1")
        assertEquals(1, auth.state.value.active?.id)
        assertTrue(auth.state.value.signedIn)
    }

    @Test
    fun signingOutRevokesTheDeviceOnTheServer() = runBlocking {
        val (auth, store) = signedIn()
        auth.signOut()?.join()
        val logout = fake.requests("/api/media/v1/auth/logout").single()
        assertEquals("Bearer snpr_device1", logout.authorization)
        assertFalse(auth.state.value.signedIn)
        assertNull(auth.state.value.active)
        assertNull(store.secret("device.refreshToken"))
    }
}
