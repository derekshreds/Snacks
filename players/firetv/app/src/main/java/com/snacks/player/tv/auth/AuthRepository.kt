package com.snacks.player.tv.auth

import com.snacks.player.tv.api.AccessTokens
import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.AuthApi
import com.snacks.player.tv.api.LoginRequest
import com.snacks.player.tv.api.ProfileList
import com.snacks.player.tv.api.ServerAddress
import com.snacks.player.tv.api.ServerEvent
import com.snacks.player.tv.api.ServerInfo
import com.snacks.player.tv.api.SnacksJson
import com.snacks.player.tv.api.TokenRequest
import com.snacks.player.tv.api.User
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

/** What the app shows: connect → sign in → pick a profile → browse. */
data class AuthState(
    val serverUrl: String? = null,
    val serverName: String = "",
    val signedIn: Boolean = false,
    val profiles: List<User> = emptyList(),
    /** The profile whose access token is live; null shows the profile picker. */
    val active: User? = null,
    /** Why the app came back to sign-in or the picker on its own (shown once there), else null. */
    val notice: String? = null,
    /** "Add profile" on the picker: the sign-in step for another account is showing (Back cancels it). */
    val addingAccount: Boolean = false,
    /** The profile left for the picker (Switch profile): "Watching now" there, focus starts on it, Cancel returns to it. */
    val previous: User? = null,
)

/**
 * Sign-in, profiles, PINs and tokens (the desktop shell's electron/auth.cjs, reduced to what a TV prototype needs).
 * - The device refresh token is kept sealed in the [DeviceStore]; access tokens live in memory only, so a PIN profile asks
 *   for its PIN again after a restart, as on the desktop.
 * - A non-PIN profile's token is renewed silently a minute before it expires and once after a 401. A PIN profile's token
 *   is renewed only while it plays (`renew: true` with the token itself as the bearer, never the PIN); otherwise it lapses
 *   and the picker asks for the PIN.
 * - A revoked refresh token (401 on `auth/token`, or `auth.revoked {reason: "device"}`) signs the device out: back to sign-in.
 *   `auth.revoked {reason: "profile"}` re-mints a no-PIN profile's token, else returns to the picker.
 * - PINs and passwords pass straight through to the server and are never stored or logged.
 */
class AuthRepository(
    private val api: AuthApi,
    private val store: DeviceStore,
    private val appScope: CoroutineScope,
    private val deviceName: () -> String,
    private val platform: () -> String,
    private val now: () -> Long = System::currentTimeMillis,
) : AccessTokens {

    private class Access(val token: String, val expiresAtMs: Long?, val profile: User)

    private val mint = Mutex()
    private val _state = MutableStateFlow(AuthState())
    val state: StateFlow<AuthState> = _state.asStateFlow()

    @Volatile private var access: Access? = null
    /** The access token a no-PIN sign-in returned, used if that same profile is picked first. */
    private var loginAccess: Access? = null

    /** True while a playback session of the active profile plays: a PIN profile's token may then be renewed. */
    @Volatile var playbackActive: Boolean = false

    /** The PIN profile token whose renewal the server refused (not asked again). */
    private var renewRefusedFor: String? = null

    override val serverBase: String? get() = _state.value.serverUrl

    /** The current access token without waiting (artwork requests); may be about to expire. */
    fun currentAccessToken(): String? = access?.token

    init {
        val url = store.string(KEY_SERVER)
        val signedIn = url != null && store.secret(KEY_REFRESH) != null
        val profiles = store.string(KEY_PROFILES)?.let { runCatching { SnacksJson.decodeFromString(ProfileList.serializer(), it).items }.getOrNull() } ?: emptyList()
        _state.value = AuthState(url, store.string(KEY_SERVER_NAME).orEmpty(), signedIn, if (signedIn) profiles else emptyList(), null)
    }

    /* ---------------- Server ---------------- */

    /** Checks the address is a Snacks media server (player API version 1) and keeps it. */
    suspend fun connect(input: String): ServerInfo {
        val base = ServerAddress.normalize(input)
            ?: throw ApiException(0, "bad_address", "Enter the server's address, like 192.168.1.20:6767.")
        val info = try {
            api.server(base)
        } catch (error: ApiException) {
            if (error.code == "server_disabled") throw error
            if (error.status == 0) throw error
            throw ApiException(error.status, "not_snacks", "This address isn't a Snacks media server, or it needs an update.")
        }
        if (info.apiVersion != 1) throw ApiException(200, "not_snacks", "This address isn't a Snacks media server, or it needs an update.")
        if (_state.value.serverUrl != base) forgetDevice()
        store.putString(KEY_SERVER, base)
        store.putString(KEY_SERVER_NAME, info.name)
        _state.update { it.copy(serverUrl = base, serverName = info.name) }
        return info
    }

    /** Back from sign-in: choose another server. */
    fun forgetServer() {
        forgetDevice()
        store.putString(KEY_SERVER, null)
        store.putString(KEY_SERVER_NAME, null)
        _state.value = AuthState()
    }

    /* ---------------- Sign-in and profiles ---------------- */

    suspend fun signIn(username: String, password: String) {
        val base = _state.value.serverUrl ?: throw ApiException(0, "needs_server", "Connect to a Snacks server first.")
        val name = username.trim()
        if (name.isEmpty() || password.isEmpty() || password.length > 1024) throw ApiException(400, "bad_request", "Enter your Snacks username and password.")
        val answer = api.login(base, LoginRequest(name, password, deviceName(), platform()))
        // A sign-in replaces this TV's previous one: revoke it on the server (best effort), as the desktop does.
        store.secret(KEY_REFRESH)?.let { previous -> appScope.launch { runCatching { api.logout(base, previous) } } }
        store.putSecret(KEY_REFRESH, answer.refreshToken)
        var profiles = listOf(answer.user)
        if (answer.householdScoped) {
            runCatching { api.profiles(base, answer.refreshToken) }.getOrNull()?.let { listed ->
                profiles = listOf(answer.user) + listed.filter { it.id != answer.user.id }
            }
        }
        saveProfiles(profiles)
        val token = answer.accessToken
        loginAccess = if (token != null && !answer.user.hasPin) Access(token, ServerAddress.parseInstantMillis(answer.expiresAt), answer.user) else null
        _state.update { it.copy(signedIn = true, profiles = profiles, active = null, notice = null, addingAccount = false) }
        // One profile and no PIN: straight in.
        val held = loginAccess
        if (profiles.size == 1 && held != null) {
            loginAccess = null
            install(held)
        }
    }

    /** Reads the device's profiles again (household devices); a revoked device signs out. */
    suspend fun refreshProfiles() {
        val base = _state.value.serverUrl ?: return
        val refresh = store.secret(KEY_REFRESH) ?: return
        try {
            val listed = api.profiles(base, refresh)
            if (listed.isNotEmpty()) saveProfiles(listed)
            _state.update { it.copy(profiles = if (listed.isNotEmpty()) listed else it.profiles) }
        } catch (error: ApiException) {
            if (error.status == 401) deviceSignedOut(SIGNED_OUT)
        }
    }

    /** At launch: a single profile without a PIN is entered at once; otherwise the picker shows. */
    suspend fun resume() {
        val current = _state.value
        if (!current.signedIn || current.active != null) return
        refreshProfiles()
        val profiles = _state.value.profiles
        val only = profiles.singleOrNull()
        if (only != null && !only.hasPin && _state.value.signedIn) {
            runCatching { activate(only.id, null) }
        }
    }

    /** Mints an access token for [profileId] (with its [pin] when it has one) and makes it the active profile. */
    suspend fun activate(profileId: Int, pin: String?) {
        if (pin != null && !AccessRules.isValidPin(pin)) throw ApiException(400, "bad_request", "Enter a PIN of 4 to 8 digits.")
        loginAccess?.let { held ->
            loginAccess = null
            if (held.profile.id == profileId && pin == null && !AccessRules.needsRefresh(held.expiresAtMs, now())) {
                install(held)
                return
            }
        }
        mint.withLock { mintLocked(profileId, pin, renewWith = null) }
    }

    /**
     * "Add profile" (the desktop's Who's watching? → sign in another account). This TV keeps one account at a time, so a
     * sign-in here replaces the current account's profiles; [cancelAddAccount] returns to the picker unchanged.
     */
    fun beginAddAccount() = _state.update { it.copy(addingAccount = true) }

    fun cancelAddAccount() = _state.update { it.copy(addingAccount = false) }

    /** Leaves the active profile (the picker shows). The server keeps its token until it expires. */
    fun leaveProfile(notice: String? = null) {
        access = null
        playbackActive = false
        _state.update { it.copy(active = null, notice = notice, previous = it.active ?: it.previous) }
    }

    /** Signs this device out on the server (best effort, off any screen's scope) and forgets it here; the call's job. */
    fun signOut(): Job? {
        val base = _state.value.serverUrl
        val refresh = store.secret(KEY_REFRESH)
        forgetDevice()
        _state.update { AuthState(serverUrl = it.serverUrl, serverName = it.serverName) }
        return if (base != null && refresh != null) appScope.launch { runCatching { api.logout(base, refresh) } } else null
    }

    /** An event of the stream opened with [token]: `auth.revoked` ends or renews this access ([onRevoked]). */
    suspend fun onServerEvent(event: ServerEvent, token: String) {
        if (event.name != "auth.revoked") return
        val reason = runCatching { SnacksJson.parseToJsonElement(event.data).jsonObject["reason"]?.jsonPrimitive?.content }.getOrNull()
        onRevoked(reason, token)
    }

    /** The screens showed the notice. */
    fun noticeShown() = _state.update { it.copy(notice = null) }

    /* ---------------- Server events ---------------- */

    /**
     * `auth.revoked` from the event stream of [token]: `device` — this TV's sign-in ended (signed out, revoked, its owner
     * disabled): back to sign-in. `profile` — the profile's access changed (PIN, restrictions, another profile activated
     * here): a no-PIN profile gets a fresh token silently, otherwise the picker asks again.
     */
    suspend fun onRevoked(reason: String?, token: String) {
        if (reason == "device") {
            deviceSignedOut(SIGNED_OUT)
            return
        }
        mint.withLock {
            val current = access ?: return@withLock
            if (current.token != token) return@withLock          // already replaced
            if (current.profile.hasPin) {
                leaveProfile(PROFILE_CHANGED)
                return@withLock
            }
            try {
                mintLocked(current.profile.id, null, renewWith = null)
            } catch (error: ApiException) {
                if (_state.value.signedIn) leaveProfile(PROFILE_CHANGED)
            }
        }
    }

    /* ---------------- Access tokens ---------------- */

    override suspend fun accessToken(): String {
        val current = access ?: throw ApiException(401, "unauthorized", "Choose a profile to continue.")
        if (!AccessRules.needsRefresh(current.expiresAtMs, now())) return current.token
        return mint.withLock {
            val again = access ?: throw ApiException(401, "unauthorized", "Choose a profile to continue.")
            when {
                !AccessRules.needsRefresh(again.expiresAtMs, now()) -> again.token
                !again.profile.hasPin -> mintLocked(again.profile.id, null, renewWith = null)
                // A refused renewal is remembered for that token (electron/auth.cjs renewRefused): each try costs a mint.
                playbackActive && renewRefusedFor != again.token -> runCatching { mintLocked(again.profile.id, null, renewWith = again.token) }
                    .onFailure { renewRefusedFor = again.token }
                    .getOrNull() ?: stillValid(again)
                else -> stillValid(again)
            }
        }
    }

    override suspend fun recover(stale: String): String? = mint.withLock {
        val current = access ?: return@withLock null
        if (current.token != stale) return@withLock current.token
        if (current.profile.hasPin) {
            // A PIN profile's token ended: the picker asks for the PIN.
            leaveProfile(PIN_AGAIN)
            return@withLock null
        }
        runCatching { mintLocked(current.profile.id, null, renewWith = null) }.getOrNull()
    }

    private fun stillValid(current: Access): String {
        if (!AccessRules.expired(current.expiresAtMs, now())) return current.token
        leaveProfile(PIN_AGAIN)
        throw ApiException(401, "unauthorized", "Enter the PIN for this profile.")
    }

    /** POST auth/token. Caller holds [mint]. */
    private suspend fun mintLocked(profileId: Int, pin: String?, renewWith: String?): String {
        val base = _state.value.serverUrl ?: throw ApiException(0, "needs_server", "Connect to a Snacks server first.")
        val refresh = store.secret(KEY_REFRESH) ?: run {
            deviceSignedOut(SIGNED_OUT)
            throw ApiException(401, "unauthorized", "Sign in again to use this profile.")
        }
        val request = TokenRequest(refresh, profileId, pin, if (renewWith != null) true else null)
        val answer = try {
            api.token(base, request, renewWith)
        } catch (error: ApiException) {
            if (error.status == 401) deviceSignedOut(SIGNED_OUT)
            if (error.status == 403 && error.code == "forbidden") refreshProfiles()
            throw error
        }
        install(Access(answer.accessToken, ServerAddress.parseInstantMillis(answer.expiresAt), answer.user))
        return answer.accessToken
    }

    private fun install(next: Access) {
        access = next
        store.putInt(KEY_LAST_PROFILE, next.profile.id)
        val profiles = _state.value.profiles.map { if (it.id == next.profile.id) next.profile else it }
        if (profiles != _state.value.profiles) saveProfiles(profiles)
        _state.update { it.copy(profiles = profiles, active = next.profile, notice = null) }
    }

    private fun deviceSignedOut(notice: String) {
        forgetDevice()
        _state.update { AuthState(serverUrl = it.serverUrl, serverName = it.serverName, notice = notice) }
    }

    private fun forgetDevice() {
        access = null
        loginAccess = null
        playbackActive = false
        store.putSecret(KEY_REFRESH, null)
        store.putString(KEY_PROFILES, null)
        store.putInt(KEY_LAST_PROFILE, null)
    }

    private fun saveProfiles(profiles: List<User>) {
        store.putString(KEY_PROFILES, SnacksJson.encodeToString(ProfileList.serializer(), ProfileList(profiles)))
    }

    companion object {
        const val SIGNED_OUT = "This TV was signed out. Sign in again."
        const val PROFILE_CHANGED = "This profile changed on the server. Choose it again."
        const val PIN_AGAIN = "Enter the PIN to keep watching."
        private const val KEY_SERVER = "server.url"
        private const val KEY_SERVER_NAME = "server.name"
        private const val KEY_REFRESH = "device.refreshToken"
        private const val KEY_PROFILES = "device.profiles"
        private const val KEY_LAST_PROFILE = "device.lastProfile"
    }
}
