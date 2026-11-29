package com.snacks.player.tv.auth

import android.util.Log
import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.User
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.launch
import java.io.File

/**
 * Debug builds only: repeatable on-TV checks without typing on the remote. Launch extras:
 * - `debugServer` (string) connects to that server;
 * - `debugLogin` (bool) signs in from a one-shot file in the app's own private storage (`files/debug-login.txt`: the
 *   password alone, or server / username / password on three lines; `debugServer` and `debugUser` fill in the rest). The
 *   file is deleted as soon as it is read and nothing of it is ever logged;
 * - `debugProfile` (username, display name or id) enters that profile (a PIN profile is left to the picker);
 * - `debugTitle` (a title of any kind, an album too) or `debugItem` (an id) opens it; `debugPlay` (bool) plays it (an album
 *   plays from its first track with Now Playing on top), `debugFromStart` from the start;
 * - `debugScreen`: `search` (with `debugQuery`, the text as if typed), `settings`, `album` (the first album; with
 *   `debugPlay` it plays) or `profiles` (the picker, as the avatar opens it), each opened over Home.
 * With `--ez mute true` playback is silent.
 */
object DebugSignIn {

    const val EXTRA = "debugLogin"
    const val EXTRA_SERVER = "debugServer"
    const val EXTRA_USER = "debugUser"
    const val EXTRA_PROFILE = "debugProfile"
    const val EXTRA_TITLE = "debugTitle"
    const val EXTRA_ITEM = "debugItem"
    const val EXTRA_PLAY = "debugPlay"
    const val EXTRA_FROM_START = "debugFromStart"
    const val EXTRA_SCREEN = "debugScreen"
    const val EXTRA_QUERY = "debugQuery"
    const val FILE = "debug-login.txt"
    private const val TAG = "SnacksDebugSignIn"

    class Credentials(val server: String, val username: String, val password: String) {
        override fun toString(): String = "Credentials(server=$server, username=$username)"
    }

    /** What a debug launch asks for (all optional). */
    class Launch(
        val server: String? = null,
        val user: String? = null,
        val login: Boolean = false,
        val profile: String? = null,
        val title: String? = null,
        val item: Int? = null,
        val play: Boolean = false,
        val fromStart: Boolean = false,
        val screen: String? = null,
        val query: String? = null,
    )

    /** A title to open once Home is up, consumed by the browse screen. */
    class TitleRequest(
        val title: String?,
        val item: Int?,
        val play: Boolean,
        val fromStart: Boolean,
        val screen: String? = null,
        val query: String? = null,
    )

    val pendingTitle = MutableStateFlow<TitleRequest?>(null)

    /** Text for the Search screen to start with (a debug `debugQuery`), taken once. */
    val pendingQuery = MutableStateFlow<String?>(null)

    /**
     * The sign-in file: three lines (server, username, password), or the password alone with [server] and [user] from the
     * extras (an extra wins over the file). Null when something is missing. Pure: unit-tested.
     */
    fun parse(text: String, server: String? = null, user: String? = null): Credentials? {
        val lines = text.split('\n').map { it.trimEnd('\r') }.dropLastWhile { it.isEmpty() }
        val (fileServer, fileUser, password) = when (lines.size) {
            1 -> Triple(null, null, lines[0])
            3 -> Triple(lines[0].trim(), lines[1].trim(), lines[2])
            else -> return null
        }
        val finalServer = server?.takeIf { it.isNotBlank() } ?: fileServer
        val finalUser = user?.takeIf { it.isNotBlank() } ?: fileUser
        if (finalServer.isNullOrBlank() || finalUser.isNullOrBlank() || password.isEmpty()) return null
        return Credentials(finalServer, finalUser, password)
    }

    /** The profile a debug launch names: by id, username or display name (case-insensitive). Pure. */
    fun matchProfile(query: String, profiles: List<User>): User? {
        val wanted = query.trim()
        wanted.toIntOrNull()?.let { id -> profiles.firstOrNull { it.id == id }?.let { return it } }
        return profiles.firstOrNull { it.username.equals(wanted, ignoreCase = true) }
            ?: profiles.firstOrNull { it.displayName.equals(wanted, ignoreCase = true) }
    }

    /** The search result a debug title means: the exact title (movies and shows first), else one starting with it, else the first. Pure. */
    fun matchTitle(query: String, items: List<Item>): Item? {
        val wanted = query.trim()
        val ranked = items.sortedBy { if (it.type == "movie" || it.type == "show") 0 else 1 }
        return ranked.firstOrNull { it.title.equals(wanted, ignoreCase = true) }
            ?: ranked.firstOrNull { it.title.startsWith(wanted, ignoreCase = true) }
            ?: ranked.firstOrNull()
    }

    fun run(debugBuild: Boolean, launch: Launch, filesDir: File, auth: AuthRepository, scope: CoroutineScope) {
        if (!debugBuild) return
        val credentials = if (launch.login) readFile(filesDir, launch) else null
        scope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                val server = credentials?.server ?: launch.server
                if (server != null) auth.connect(server)
                if (credentials != null) {
                    auth.signIn(credentials.username, credentials.password)
                    Log.i(TAG, "signed in")
                }
                launch.profile?.let { wanted ->
                    // A debug launch that names a profile leaves the "Add profile" sign-in step (no Back on a root).
                    auth.cancelAddAccount()
                    if (auth.state.value.signedIn) auth.refreshProfiles()
                    val profile = matchProfile(wanted, auth.state.value.profiles)
                    when {
                        profile == null -> Log.w(TAG, "no such profile")
                        profile.hasPin -> Log.w(TAG, "a PIN profile: left to the picker")
                        auth.state.value.active?.id != profile.id -> {
                            if (auth.state.value.active != null) auth.leaveProfile()
                            auth.activate(profile.id, null)
                            Log.i(TAG, "profile entered")
                        }
                    }
                }
            } catch (error: ApiException) {
                Log.w(TAG, "debug launch failed: ${error.code} (${error.status})")
            }
            if (launch.title != null || launch.item != null || launch.screen != null) {
                pendingTitle.value = TitleRequest(launch.title, launch.item, launch.play, launch.fromStart, launch.screen, launch.query)
            }
        }
    }

    private fun readFile(dir: File, launch: Launch): Credentials? {
        val file = File(dir, FILE)
        if (!file.exists()) {
            Log.w(TAG, "no sign-in file")
            return null
        }
        val text = runCatching { file.readText() }.getOrNull()
        file.delete()
        val credentials = text?.let { parse(it, launch.server, launch.user) }
        if (credentials == null) Log.w(TAG, "sign-in file unreadable")
        return credentials
    }
}
