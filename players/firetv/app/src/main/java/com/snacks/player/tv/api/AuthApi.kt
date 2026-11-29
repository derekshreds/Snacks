package com.snacks.player.tv.api

import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull

/**
 * The anonymous and device-token routes: `GET server`, `POST auth/login`, `POST auth/token`, `GET profiles`,
 * `POST auth/logout`. `profiles` and `logout` take the device's refresh token as the bearer — the only routes that do.
 */
class AuthApi(private val http: HttpCore) {

    private fun url(base: String, path: String): HttpUrl = (base.trimEnd('/') + "/api/media/v1/" + path).toHttpUrlOrNull()
        ?: throw ApiException(0, "unreachable", "That isn't a server address this app can use.")

    suspend fun server(base: String): ServerInfo =
        http.send("GET", url(base, "server"), null, null, ServerInfo.serializer())!!

    suspend fun login(base: String, body: LoginRequest): LoginResponse =
        http.send("POST", url(base, "auth/login"), null, http.jsonBody(SnacksJson.encodeToString(LoginRequest.serializer(), body)), LoginResponse.serializer())!!

    /** `bearer`: the current access token when renewing a PIN profile's token while it plays (`renew: true`). */
    suspend fun token(base: String, body: TokenRequest, bearer: String? = null): TokenResponse =
        http.send("POST", url(base, "auth/token"), bearer, http.jsonBody(SnacksJson.encodeToString(TokenRequest.serializer(), body)), TokenResponse.serializer())!!

    suspend fun profiles(base: String, refreshToken: String): List<User> =
        http.send("GET", url(base, "profiles"), refreshToken, null, ProfileList.serializer())!!.items

    suspend fun logout(base: String, refreshToken: String) {
        http.send<Unit>("POST", url(base, "auth/logout"), refreshToken, null, null)
    }
}
