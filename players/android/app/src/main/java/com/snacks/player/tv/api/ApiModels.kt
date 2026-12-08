package com.snacks.player.tv.api

import kotlinx.serialization.Serializable

// Wire shapes of the Snacks Player API (/api/media/v1). Every member beyond what the screens need is left out,
// and the JSON reader ignores unknown members: the server only ever adds members.
// Request classes are plain classes (not data classes) so no toString() can ever print a password, PIN or token.

/* ---------- Errors ---------- */

@Serializable
data class ApiErrorBody(
    val error: String? = null,
    val message: String? = null,
    val retryAfterSeconds: Int? = null,
    /** Why (`410 session_expired`: expired, shutdown, revoked …; `503 capacity`: busy, no_encoder, preparing). */
    val reason: String? = null,
)

/* ---------- Server and accounts ---------- */

@Serializable
data class ServerInfo(
    val name: String = "Snacks",
    val version: String = "",
    val apiVersion: Int = 0,
    val mediaServer: MediaServerInfo = MediaServerInfo(),
)

@Serializable
data class MediaServerInfo(
    val accountsConfigured: Boolean = false,
    val householdProfiles: Boolean = false,
)

@Serializable
class LoginRequest(
    val username: String,
    val password: String,
    val deviceName: String,
    val platform: String,
)

@Serializable
class LoginResponse(
    val refreshToken: String,
    val accessToken: String? = null,
    val expiresAt: String? = null,
    val user: User,
    val householdScoped: Boolean = false,
)

@Serializable
class TokenRequest(
    val refreshToken: String,
    val profileId: Int? = null,
    val pin: String? = null,
    val renew: Boolean? = null,
)

@Serializable
class TokenResponse(
    val accessToken: String,
    val expiresAt: String,
    val user: User,
)

@Serializable
data class User(
    val id: Int,
    val username: String = "",
    val displayName: String = "",
    val hasPin: Boolean = false,
    /** The PIN's length when the server knows it (the pad unlocks as its last digit goes in), else null. */
    val pinLength: Int? = null,
    val restricted: Boolean = false,
    val avatar: Avatar = Avatar(),
) {
    val name: String get() = displayName.ifBlank { username }
}

@Serializable
data class Avatar(
    val color: String = "#5b6b84",
    val initials: String = "?",
)

@Serializable
data class ProfileList(val items: List<User> = emptyList())

/* ---------- Browse ---------- */

@Serializable
data class Artwork(
    val poster: String? = null,
    val backdrop: String? = null,
    val logo: String? = null,
    val thumb: String? = null,
    val backdropTextless: String? = null,
    val colors: ArtworkColors? = null,
)

@Serializable
data class ArtworkColors(
    val background: String? = null,
    val accent: String? = null,
)

@Serializable
data class ItemRef(
    val id: Int,
    val type: String = "",
    val title: String = "",
    val index: Int? = null,
    val artwork: Artwork = Artwork(),
)

@Serializable
data class UserState(
    val positionSeconds: Double = 0.0,
    val completed: Boolean = false,
    val inMyList: Boolean = false,
    val durationSeconds: Double? = null,
    val leafCount: Int? = null,
    val watchedLeafCount: Int? = null,
    /** Episodes added since the profile last watched (a show's "2 new episodes"). */
    val newLeafCount: Int? = null,
)

@Serializable
data class PlayTarget(
    val itemId: Int,
    val label: String = "Play",
    val positionSeconds: Double = 0.0,
    val durationSeconds: Double? = null,
)

/** A compact episode: Home's `nextEpisode` and the detail pages' (`ItemSummary`) share these members. */
@Serializable
data class EpisodeRef(
    val id: Int,
    val title: String = "",
    val parentIndex: Int? = null,
    val index: Int? = null,
    val durationSeconds: Double? = null,
    val userState: UserState = UserState(),
)

@Serializable
data class Version(
    val id: Int,
    val label: String = "",
    val playable: Boolean = true,
    /** Its audio streams and subtitle tracks (for the viewer's choice carried onto the next title). */
    val audio: List<VersionAudio> = emptyList(),
    val subtitles: List<VersionSubtitle> = emptyList(),
)

/** An audio stream of a version (its ffprobe index). */
@Serializable
data class VersionAudio(
    val index: Int,
    val codec: String = "",
    val channels: Int = 0,
    val language: String? = null,
    val title: String? = null,
    val default: Boolean = false,
)

/** A subtitle track of a version (embedded or a separate file). */
@Serializable
data class VersionSubtitle(
    val id: String,
    val source: String = "",
    val codec: String = "",
    val language: String? = null,
    val title: String? = null,
    val forced: Boolean = false,
    val default: Boolean = false,
    val imageBased: Boolean = false,
)

@Serializable
data class CastMember(
    val personId: Int = 0,
    val name: String = "",
    val character: String? = null,
    /** Server-relative artwork path of the portrait, or null. */
    val profile: String? = null,
)

/** A crew credit (`Creator`, `Director`, `Writer`, `Screenplay`): crew carry no portrait on the wire. */
@Serializable
data class CrewMember(
    val personId: Int = 0,
    val name: String = "",
    val job: String = "",
)

@Serializable
data class Trailer(val name: String = "", val site: String = "", val key: String = "")

/** `GET people/{id}`: the person and their titles this profile may see (no roles). */
@Serializable
data class PersonPage(val person: Person, val items: List<Item> = emptyList())

@Serializable
data class Person(val id: Int, val name: String = "", val profile: String? = null)

/**
 * `ItemSummary` and everything Home cards and `GET /items/{id}` add to it (movie, show, season, episode), all optional.
 * A repeated Home card (`evidenceFrom`) leaves the evidence members out.
 */
@Serializable
data class Item(
    val id: Int,
    val type: String = "",
    val title: String = "",
    val year: Int? = null,
    val parent: ItemRef? = null,
    val grandparent: ItemRef? = null,
    val index: Int? = null,
    val parentIndex: Int? = null,
    val contentRating: String? = null,
    val runtimeMinutes: Int? = null,
    val durationSeconds: Double? = null,
    val genres: List<String> = emptyList(),
    val communityRating: Double? = null,
    val artwork: Artwork = Artwork(),
    val badges: List<String> = emptyList(),
    val available: Boolean = true,
    val userState: UserState = UserState(),
    val overview: String? = null,
    val tagline: String? = null,
    val releaseDate: String? = null,
    val evidenceFrom: String? = null,
    /** A Home card's server-made preview clip (`/api/media/v1/previews/….mp4`), when it has one. */
    val previewUrl: String? = null,
    val playTarget: PlayTarget? = null,
    val nextEpisode: EpisodeRef? = null,
    val seasonCount: Int? = null,
    val remainingSeconds: Double? = null,
    val show: ItemRef? = null,
    val season: ItemRef? = null,
    val seasons: List<Item> = emptyList(),
    val episodes: List<Item> = emptyList(),
    val versions: List<Version> = emptyList(),
    val cast: List<CastMember> = emptyList(),
    val crew: List<CrewMember> = emptyList(),
    val studio: String? = null,
    /** A show's status ("Returning Series", "Ended"). */
    val status: String? = null,
    val trailers: List<Trailer> = emptyList(),
    /** "More like this". */
    val related: List<Item> = emptyList(),
    /* Music (artist, album and track details). */
    val artistName: String? = null,
    val artist: ItemRef? = null,
    val album: ItemRef? = null,
    val albums: List<Item> = emptyList(),
    val appearsOn: List<Item> = emptyList(),
    val topTracks: List<Item> = emptyList(),
    val tracks: List<Item> = emptyList(),
    val totalDurationSeconds: Double? = null,
)

/**
 * A user-state mutation's answer (`StateChange`): the items whose state changed, and, for a change to a show's episodes,
 * the show's next episode by the server's NextUp rule (null: caught up). An answer without the member keeps
 * [NEXT_NOT_SENT].
 */
@Serializable
data class StateChange(val changed: List<ChangedState> = emptyList(), val nextEpisode: EpisodeRef? = NEXT_NOT_SENT) {
    companion object {
        /** No `nextEpisode` in the answer (a write that is not a show's, or an older server). */
        val NEXT_NOT_SENT = EpisodeRef(id = -1)
    }
}

@Serializable
data class ChangedState(val id: Int, val userState: UserState = UserState())

@Serializable
data class HomeRow(
    val id: String,
    val title: String = "",
    val kind: String = "posters",
    val items: List<Item> = emptyList(),
)

@Serializable
data class HomePage(
    val featured: List<Item> = emptyList(),
    val rows: List<HomeRow> = emptyList(),
)

/** `GET items/index`: a grid's titles by first letter ("#" for others), in the grid's order: each letter's first title and count. */
@Serializable
data class LetterIndex(val letters: List<LetterEntry> = emptyList())

@Serializable
data class LetterEntry(val letter: String = "", val offset: Int = 0, val count: Int = 0)

@Serializable
data class ItemsPage(
    val items: List<Item> = emptyList(),
    val total: Int = 0,
    /** On the first page: each filter's choices with their counts (genres most common first, decades newest first). */
    val facets: Facets? = null,
)

@Serializable
data class Facets(
    val genres: List<GenreFacet> = emptyList(),
    val decades: List<DecadeFacet> = emptyList(),
    val contentRatings: List<RatingFacet> = emptyList(),
    val resolutions: List<ResolutionFacet> = emptyList(),
    val hdr: Int = 0,
)

@Serializable
data class RatingFacet(val rating: String = "", val count: Int = 0)

@Serializable
data class ResolutionFacet(val name: String = "", val count: Int = 0)

/** `GET libraries`: the libraries this profile may see, with what each holds. */
@Serializable
data class LibrariesPage(val items: List<LibrarySummary> = emptyList())

@Serializable
data class LibrarySummary(val id: Int, val name: String = "", val kind: String = "", val itemCounts: LibraryCounts = LibraryCounts())

@Serializable
data class LibraryCounts(val movie: Int = 0, val show: Int = 0, val album: Int = 0, val artist: Int = 0)

@Serializable
data class GenreFacet(val name: String = "", val count: Int = 0)

@Serializable
data class DecadeFacet(val decade: Int = 0, val count: Int = 0)

/* ---------- Playback sessions ---------- */

@Serializable
class CreateSessionRequest(
    val itemId: Int,
    val versionId: Int? = null,
    /** null = resume from the profile's state; 0 = from the start. */
    val startPositionSeconds: Double? = null,
    val audioIndex: Int? = null,
    val subtitleId: String? = null,
    val quality: String = "auto",
    val maxBitrate: Long? = null,
    val profile: DeviceProfileWire,
)

@Serializable
data class PlaybackSession(
    val sessionId: String,
    val itemId: Int = 0,
    val versionId: Int = 0,
    val method: String = "",
    val playbackUrl: String,
    val mimeType: String = "",
    val durationSeconds: Double = 0.0,
    val startPositionSeconds: Double = 0.0,
    val audioTracks: List<SessionAudioTrack> = emptyList(),
    val subtitleTracks: List<SessionSubtitleTrack> = emptyList(),
    val markers: Markers = Markers(),
    val heartbeatSeconds: Int = 10,
    val leaseSeconds: Int = 60,
    val firstFrameSeconds: Double = 0.0,
    val transcode: TranscodeInfo? = null,
    /** Video variants, best first (`orig` or a rung height). */
    val variants: List<SessionVariant> = emptyList(),
    /** Server-relative trickplay manifest, or null. */
    val trickplayUrl: String? = null,
    /** The next episode, if any (Up Next). */
    val next: Item? = null,
)

@Serializable
data class SessionVariant(
    val id: String,
    val label: String = "",
    val height: Int = 0,
    val bitrate: Long = 0,
    val codec: String = "",
    val hdr: String? = null,
    val quality: String = "original",
)

/** `GET …/trickplay.json`: thumbnail n shows playback time n · intervalSeconds (plus timeOffsetSeconds on Continue cards). */
@Serializable
data class TrickplayManifest(
    val intervalSeconds: Double,
    val tileWidth: Int,
    val tileHeight: Int,
    val columns: Int,
    val rows: Int,
    val sheets: List<String> = emptyList(),
    val timeOffsetSeconds: Double? = null,
)

/** `GET /me/preferences`. */
@Serializable
data class Preferences(
    val audioLanguage: String? = null,
    val subtitleLanguage: String? = null,
    val subtitleMode: String = "foreign",
    /** Which kind of subtitle track is picked first: regular, sdh or forced (the others in the language stand in). */
    val subtitleType: String = "regular",
    /**
     * Whether a forced subtitle track may be picked automatically (the title's default, the carry to the next title); off,
     * only when the viewer picks one. Null: a server without the setting (its forced tracks stay automatic).
     */
    val autoForcedSubtitles: Boolean? = null,
    val autoplayNext: Boolean = true,
)

@Serializable
data class SearchPage(val query: String = "", val groups: List<SearchGroup> = emptyList())

@Serializable
data class SearchGroup(val type: String = "", val items: List<Item> = emptyList())

@Serializable
data class SessionAudioTrack(
    val index: Int,
    val label: String = "",
    val language: String? = null,
    val codec: String = "",
    val channels: Int = 0,
    val selected: Boolean = false,
    val inPlaylist: Boolean = true,
)

@Serializable
data class SessionSubtitleTrack(
    val id: String,
    val label: String = "",
    val language: String? = null,
    val forced: Boolean = false,
    val imageBased: Boolean = false,
    val selected: Boolean = false,
    val url: String? = null,
    /** The track's codec (ffprobe's name for an embedded track, the format for a separate file): `subrip`, `hdmv_pgs_subtitle`. */
    val codec: String? = null,
)

@Serializable
data class Markers(
    val introStartSeconds: Double? = null,
    val introEndSeconds: Double? = null,
    val creditsStartSeconds: Double? = null,
)

@Serializable
data class TranscodeInfo(
    val reason: String? = null,
)

@Serializable
class ProgressRequest(
    val positionSeconds: Double,
    val state: String,
)

@Serializable
data class ProgressAnswer(
    val expiresAt: String? = null,
    val stored: Boolean? = null,
)

/* ---------- Device profile (POST /playback/sessions `profile`) ---------- */

@Serializable
data class DeviceProfileWire(
    val directPlay: DirectPlayWire,
    val mse: MseWire,
    val hdr: List<String>,
    val maxWidth: Int,
    val maxHeight: Int,
    val maxAudioChannels: Int,
    val audioTrackSwitching: Boolean,
    /** Dolby Vision profiles the TV decodes and shows as Dolby Vision (the server then sends them with their Dolby Vision). */
    val dolbyVision: List<Int> = emptyList(),
    /** The codec lists are the TV's real decoders and passthrough outputs, so the server believes them (Dolby, DTS audio). */
    val exactCodecs: Boolean = false,
)

@Serializable
data class DirectPlayWire(
    val containers: List<String>,
    val videoCodecs: List<String>,
    val audioCodecs: List<String>,
)

@Serializable
data class MseWire(
    val videoCodecs: List<MseVideoCodecWire>,
    val audioCodecs: List<String>,
)

@Serializable
data class MseVideoCodecWire(
    val codec: String,
    val maxLevel: Int? = null,
    val maxBitDepth: Int? = null,
)
