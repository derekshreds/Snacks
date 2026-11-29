package com.snacks.player.tv.data

import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.SearchPage
import com.snacks.player.tv.api.SnacksJson
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.builtins.serializer

/** A small string store (SharedPreferences on the TV, a map in tests). */
interface KeyValueStore {
    fun get(key: String): String?
    fun set(key: String, value: String?)
}

/** Search as the desktop player does it (renderer/js/views/search-model.js). Pure: unit-tested. */
object SearchModel {

    /** Every type the server searches, in the order results are shown. */
    val TYPES = listOf("movie", "show", "episode", "artist", "album", "track")
    private val LABELS = mapOf("movie" to "Movies", "show" to "TV Shows", "episode" to "Episodes", "artist" to "Artists", "album" to "Albums", "track" to "Songs")

    /** Typing settles this long before a query goes out. */
    const val DEBOUNCE_MS = 300L

    fun label(type: String): String = LABELS[type] ?: type

    /** Trims, collapses whitespace and caps the length at the server's 200. */
    fun normalize(value: String): String = value.replace(Regex("\\s+"), " ").trim().take(200)

    class Group(val type: String, val label: String, val items: List<Item>)

    /** The non-empty groups in contract order. */
    fun visibleGroups(page: SearchPage): List<Group> {
        val byType = page.groups.associateBy { it.type }
        return TYPES.mapNotNull { type -> byType[type]?.takeIf { it.items.isNotEmpty() }?.let { Group(type, label(type), it.items) } }
    }
}

/** Recent searches, newest first, at most [cap], one list per profile (the desktop's createRecentSearches). */
class RecentSearches(private val store: KeyValueStore, private val key: String, private val cap: Int = 8) {
    private val codec = ListSerializer(String.serializer())

    fun list(): List<String> = runCatching { SnacksJson.decodeFromString(codec, store.get(key) ?: "[]") }
        .getOrDefault(emptyList()).filter { it.isNotBlank() }.take(cap)

    fun add(value: String): List<String> {
        val query = SearchModel.normalize(value)
        if (query.isEmpty()) return list()
        return save(listOf(query) + list().filter { !it.equals(query, ignoreCase = true) })
    }

    fun remove(value: String): List<String> = save(list().filter { it != value })

    fun clear(): List<String> = save(emptyList())

    private fun save(items: List<String>): List<String> {
        val kept = items.take(cap)
        store.set(key, SnacksJson.encodeToString(codec, kept))
        return kept
    }
}
