package com.snacks.player.tv.api

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext
import kotlinx.serialization.DeserializationStrategy
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.Json
import okhttp3.Call
import okhttp3.Callback
import okhttp3.HttpUrl
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import java.io.IOException
import java.util.concurrent.TimeUnit
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

/** The one JSON configuration: unknown members ignored (the contract only adds), nulls left out of requests. */
val SnacksJson: Json = Json {
    ignoreUnknownKeys = true
    explicitNulls = false
    coerceInputValues = true
    encodeDefaults = true
}

/**
 * A failed API call. [status] is the HTTP status (0 when the server could not be reached), [code] the contract's
 * error code (`pin_required`, `stream_limit` …). The message is the server's sentence, never a credential.
 */
class ApiException(
    val status: Int,
    val code: String,
    override val message: String,
    val retryAfterSeconds: Int? = null,
    val reason: String? = null,
) : IOException(message)

private val JsonMedia = "application/json".toMediaType()

/** Shared OkHttp client: no logging interceptor (headers carry tokens), no redirects (a redirect is refused). */
fun newHttpClient(): OkHttpClient = OkHttpClient.Builder()
    .connectTimeout(10, TimeUnit.SECONDS)
    .readTimeout(30, TimeUnit.SECONDS)
    .writeTimeout(30, TimeUnit.SECONDS)
    .followRedirects(false)
    .followSslRedirects(false)
    .build()

/** Small JSON-over-HTTP helper shared by [AuthApi] and [MediaApi]. */
class HttpCore(val client: OkHttpClient) {

    fun jsonBody(text: String): RequestBody = text.toRequestBody(JsonMedia)

    suspend fun <T> send(
        method: String,
        url: HttpUrl,
        bearer: String?,
        body: RequestBody?,
        reader: DeserializationStrategy<T>?,
    ): T? {
        val builder = Request.Builder().url(url).header("Accept", "application/json")
        if (bearer != null) builder.header("Authorization", "Bearer $bearer")
        val request = builder.method(method, body ?: if (method == "POST" || method == "PUT" || method == "PATCH") jsonBody("") else null).build()
        val answer = try {
            client.newCall(request).await()
        } catch (cancel: kotlinx.coroutines.CancellationException) {
            throw cancel
        } catch (error: IOException) {
            throw ApiException(0, "unreachable", "Couldn't reach the Snacks server. Check the address and that Snacks is running.")
        }
        val text = answer.text
        if (answer.code in 300..399) throw ApiException(answer.code, "redirect", "The server redirected the request. Enter its final address.")
        if (answer.code !in 200..299) throw errorOf(answer, text)
        if (reader == null) return null
        // An answer the app needs that came back empty (another device at the address, a proxy): a bad answer, as a broken
        // one is, never a missing value further on.
        if (text.isEmpty()) throw ApiException(answer.code, "bad_response", "The server sent an answer this app can't read.")
        return try {
            // Decoded off the main thread: a Home page is hundreds of kilobytes, and decoding it on the main thread froze
            // every frame (the spinners stood still) on the Fire TV.
            withContext(Dispatchers.Default) { SnacksJson.decodeFromString(reader, text) }
        } catch (error: SerializationException) {
            throw ApiException(answer.code, "bad_response", "The server sent an answer this app can't read.")
        } catch (error: IllegalArgumentException) {
            throw ApiException(answer.code, "bad_response", "The server sent an answer this app can't read.")
        }
    }

    private fun errorOf(response: Answer, text: String): ApiException {
        val body = runCatching { SnacksJson.decodeFromString(ApiErrorBody.serializer(), text) }.getOrNull()
        val retry = body?.retryAfterSeconds ?: response.retryAfter?.trim()?.toIntOrNull()
        val code = body?.error ?: when (response.code) {
            401 -> "unauthorized"
            403 -> "forbidden"
            404 -> "not_found"
            else -> "http_${response.code}"
        }
        val message = body?.message ?: "The Snacks server could not complete this request (${response.code})."
        return ApiException(response.code, code, message, retry, body?.reason)
    }
}

/** A read answer: status, the one header the client uses, and the body text (bounded). */
class Answer(val code: Int, val retryAfter: String?, val text: String)

private const val MAX_BODY_CHARS = 5L * 1024 * 1024

/**
 * Suspends until the call answers. The body is read on OkHttp's thread (never the main thread); cancelling the
 * coroutine cancels the call.
 */
suspend fun Call.await(): Answer = suspendCancellableCoroutine { continuation ->
    enqueue(object : Callback {
        override fun onResponse(call: Call, response: Response) {
            val answer = try {
                response.use {
                    val body = it.body
                    val length = body?.contentLength() ?: 0L
                    if (length > MAX_BODY_CHARS) throw IOException("The server's answer is too large.")
                    // Also when the length is not told (a chunked answer): never more than the cap is read.
                    val text = body?.source()?.let { source ->
                        if (source.request(MAX_BODY_CHARS + 1)) throw IOException("The server's answer is too large.")
                        source.buffer.readUtf8()
                    }.orEmpty()
                    Answer(it.code, it.header("Retry-After"), text)
                }
            } catch (error: IOException) {
                continuation.resumeWithException(error)
                return
            } catch (error: RuntimeException) {
                // Anything else reading the answer (a bad charset, a broken stream) is a failed call, not a crash.
                continuation.resumeWithException(IOException(error))
                return
            }
            continuation.resume(answer)
        }

        override fun onFailure(call: Call, e: IOException) {
            continuation.resumeWithException(e)
        }
    })
    continuation.invokeOnCancellation { runCatching { cancel() } }
}
