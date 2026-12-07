/**
 * Typed wrappers for the optional media server's control-panel API
 * (`/api/media-server/*`), and the HTML fragments of its menu and settings pane.
 *
 * The media server's counterpart of `../api.js`: every module of the media
 * server's pages and of Settings → Media Server talks to the server through
 * {@link mediaServerApi}. It lives with the module so that a transcoder-only
 * install never downloads it — it is imported on demand by `./loader.js`, the
 * pages and the settings pane.
 */


// ---------------------------------------------------------------------------
// Internal fetch helpers
// ---------------------------------------------------------------------------

/**
 * Issues a GET and returns the parsed JSON body (as `../api.js` does).
 *
 * @param {string} url
 * @param {RequestInit} [options]
 * @returns {Promise<any>}
 * @throws {Error} When the response status is not OK.
 */
async function getJson(url, options) {
    const resp = await fetch(url, options);
    if (!resp.ok) throw new Error(`GET ${url} → ${resp.status}`);
    return resp.json();
}

/**
 * Issues a PUT with a JSON body. Unlike the other helpers, a failed response
 * rejects with the server's error-envelope sentence (`{ error, message }`) so
 * validation problems can be shown verbatim; the error also carries `status`
 * and `code`.
 *
 * @param {string}  url
 * @param {unknown} body
 * @returns {Promise<any>}
 * @throws {Error} When the response status is not OK.
 */
async function putJson(url, body) {
    return envelopeRequest('PUT', url, body ?? {});
}

/**
 * Issues a request whose failures use the media server's error envelope
 * (`{ error, message }`): a failed response rejects with the envelope's
 * sentence, and the error carries `status` and `code` (e.g. `server_disabled`,
 * `not_found`). A JSON body is sent when `body` is not undefined.
 *
 * @param {'GET'|'POST'|'PUT'|'DELETE'} method
 * @param {string}  url
 * @param {unknown} [body]
 * @returns {Promise<any>}
 * @throws {Error} When the response status is not OK.
 */
async function envelopeRequest(method, url, body) {
    // X-Requested-With: the media server's admin routes refuse unsafe requests a cross-site page could forge.
    const init = { method, cache: 'no-store', headers: { 'X-Requested-With': 'XMLHttpRequest' } };
    if (body !== undefined) {
        init.headers['Content-Type'] = 'application/json';
        init.body = JSON.stringify(body);
    }
    const resp = await fetch(url, init);
    const data = await resp.json().catch(() => null);
    if (!resp.ok) {
        const err  = new Error(data?.message || `${method} ${url} → ${resp.status}`);
        err.status = resp.status;
        err.code   = data?.error;
        // A settings 400 names each problem's setting (camelCase → message) so a form can show it inline.
        err.fieldErrors = data?.fieldErrors ?? null;
        throw err;
    }
    return data;
}

/**
 * Media Server settings, status, libraries, catalog and players
 * (`/api/media-server/*`). The module is optional and off by default; settings
 * and status work either way, every other route answers `404 server_disabled`
 * while it is off.
 */
export const mediaServerApi = {
    /** `{ settings, envLocked, defaults, status }`. */
    getSettings:  () => getJson('/api/media-server/settings', { cache: 'no-store' }),

    /** Saves and applies at once; resolves with the same shape as `getSettings`. */
    saveSettings: (settings) => putJson('/api/media-server/settings', settings),

    /** State, database, storage and counts. */
    getStatus:    () => getJson('/api/media-server/status', { cache: 'no-store' }),

    /**
     * The media server's navbar menu (`#mediaServerNav`) and its Settings pane
     * (`#mediaServerSettingsPanel`) as a parsed HTML document, whatever the
     * module's state. A page rendered while the module was off carries neither;
     * `./loader.js` inserts them from here.
     *
     * @returns {Promise<Document>}
     */
    getFragments: async () => {
        const resp = await fetch('/media-server/fragments', { cache: 'no-store', headers: { 'X-Requested-With': 'XMLHttpRequest' } });
        if (!resp.ok) throw new Error(`GET /media-server/fragments → ${resp.status}`);
        return new DOMParser().parseFromString(await resp.text(), 'text/html');
    },

    // -- Libraries (reject with the envelope's message; `err.code` is e.g. `server_disabled`) --

    /** `{ items: [Library], defaultScanIntervalMinutes }` — scan state, contents and warnings per library. */
    listLibraries:   () => envelopeRequest('GET', '/api/media-server/libraries'),

    /** One library (`Library`). */
    getLibrary:      (id) => envelopeRequest('GET', `/api/media-server/libraries/${encodeURIComponent(id)}`),

    /** Creates `{ name, kind, folders, scanIntervalMinutes, trickplayEnabled? }`; resolves `{ library, warnings }`. */
    createLibrary:   (library) => envelopeRequest('POST', '/api/media-server/libraries', library),

    /** Updates name/folders/interval/trickplayEnabled (omitted = unchanged); resolves `{ library, warnings }`. */
    updateLibrary:   (id, library) => envelopeRequest('PUT', `/api/media-server/libraries/${encodeURIComponent(id)}`, library),

    /** Deletes a library (titles and watch progress are kept). */
    deleteLibrary:   (id) => envelopeRequest('DELETE', `/api/media-server/libraries/${encodeURIComponent(id)}`),

    /** Queues a full scan, or with `{ folder }` a rescan of one folder; `{ ignoreMissingGuard }` = "scan anyway". */
    scanLibrary:     (id, options = {}) => envelopeRequest('POST', `/api/media-server/libraries/${encodeURIComponent(id)}/scan`, options),

    /** Probes every file whose last probe failed again now; resolves `{ libraryId, files }`. */
    retryLibraryProbes: (id) => envelopeRequest('POST', `/api/media-server/libraries/${encodeURIComponent(id)}/retry-probes`, {}),

    // -- Catalog & matching (same envelope rules; a transient TMDB failure is `503 capacity`) --

    /** `{ matcher, counts, music, arr }` — live matcher state, titles of `type` (the list's filter) per match state, Sonarr/Radarr catalogs. */
    getCatalogStatus: (type) => envelopeRequest('GET', `/api/media-server/catalog/status${type ? `?type=${encodeURIComponent(type)}` : ''}`),

    /** `{ items: [CatalogEntry], total }` for `{ state, type, libraryId, q, skip, take }`. */
    listCatalog: (filters = {}) => {
        const query = new URLSearchParams();
        for (const [key, value] of Object.entries(filters)) {
            if (value !== undefined && value !== null && value !== '') query.set(key, String(value));
        }
        const suffix = query.toString();
        return envelopeRequest('GET', `/api/media-server/catalog/items${suffix ? `?${suffix}` : ''}`);
    },

    /** One title with its files, seasons/episodes or tracks. */
    getCatalogItem: (id) => envelopeRequest('GET', `/api/media-server/catalog/items/${encodeURIComponent(id)}`),

    /** Search for the fix-match picker — TMDB for `movie`|`show`, MusicBrainz for `album`|`artist` (`artist`: an album's artist) → `{ provider, results }`. */
    searchCatalog: ({ type, q, year, artist }) => {
        const query = new URLSearchParams({ type, q });
        if (year) query.set('year', String(year));
        if (artist) query.set('artist', artist);
        return envelopeRequest('GET', `/api/media-server/catalog/search?${query}`);
    },

    /** Fix match: binds the title to a TMDB id, or an artist or album to `{ musicBrainzId }` (manual, locked); resolves `{ item, mergedInto, message }`. */
    matchCatalogItem: (id, target) => envelopeRequest('POST', `/api/media-server/catalog/items/${encodeURIComponent(id)}/match`,
        typeof target === 'object' && target !== null ? target : { tmdbId: target }),

    /** Unmatch an artist or album: removes what was fetched online and keeps it as it is; resolves `{ item, message }`. */
    unmatchCatalogItem: (id) => envelopeRequest('POST', `/api/media-server/catalog/items/${encodeURIComponent(id)}/unmatch`, {}),

    /** Splits one file off a movie, episode or track; resolves `{ item, message }` (the item the file now belongs to). */
    splitCatalogItem: (id, body) => envelopeRequest('POST', `/api/media-server/catalog/items/${encodeURIComponent(id)}/split`, body),

    /** Locks or unlocks a title; resolves `{ item, message }`. */
    lockCatalogItem: (id, locked) => envelopeRequest('PUT', `/api/media-server/catalog/items/${encodeURIComponent(id)}/lock`, { locked }),

    /** Refreshes one title now (bypassing caches); resolves `{ item, message }`. */
    refreshCatalogItem: (id) => envelopeRequest('POST', `/api/media-server/catalog/items/${encodeURIComponent(id)}/refresh`, {}),

    /** Retries unmatched titles and refreshes matched ones in the background; resolves `{ queued }`. */
    refreshCatalog: () => envelopeRequest('POST', '/api/media-server/catalog/refresh', {}),

    // -- Players & households (same envelope rules; saving a restriction or PIN while control-panel
    //    sign-in is off rejects with `admin_auth_required`, a busy password hasher with `capacity`) --

    /** `{ items: [Player], adminAuthEnabled, notTamperProof, ratingCountry, ratings: { movie, tv }, libraries, rules }`. */
    listPlayers: () => envelopeRequest('GET', '/api/media-server/players'),

    /** One player with its devices and what deleting it would remove: `{ player, devices, counts }`. */
    getPlayer: (id) => envelopeRequest('GET', `/api/media-server/players/${encodeURIComponent(id)}`),

    /** Creates `{ username, password, displayName?, pin?, avatarColor?, isHouseholdProfile?, enabled?, maxMovieRank?, maxTvRank?, allowUnrated?, allLibraries?, libraryIds? }`. */
    createPlayer: (player) => envelopeRequest('POST', '/api/media-server/players', player),

    /** Partial update (omitted members keep their value; a `null` rank removes the limit); resolves `{ player, devices, counts }`. */
    updatePlayer: (id, changes) => envelopeRequest('PUT', `/api/media-server/players/${encodeURIComponent(id)}`, changes),

    /** Deletes a player and everything it owns; `confirm` must be its username. */
    deletePlayer: (id, confirm) =>
        envelopeRequest('DELETE', `/api/media-server/players/${encodeURIComponent(id)}?confirm=${encodeURIComponent(confirm)}`),

    /** Sets a new password and signs every device of the player out. */
    setPlayerPassword: (id, password) => envelopeRequest('PUT', `/api/media-server/players/${encodeURIComponent(id)}/password`, { password }),

    /** Sets or changes the PIN (4–8 digits). */
    setPlayerPin: (id, pin) => envelopeRequest('PUT', `/api/media-server/players/${encodeURIComponent(id)}/pin`, { pin }),

    /** Removes the PIN. */
    clearPlayerPin: (id) => envelopeRequest('DELETE', `/api/media-server/players/${encodeURIComponent(id)}/pin`),

    /** Signs one device out; resolves `{ player, devices, counts }`. */
    revokePlayerDevice: (id, deviceId) =>
        envelopeRequest('DELETE', `/api/media-server/players/${encodeURIComponent(id)}/devices/${encodeURIComponent(deviceId)}`),

    /** Signs every device of the player out; resolves `{ player, devices, counts }`. */
    signOutPlayerEverywhere: (id) => envelopeRequest('POST', `/api/media-server/players/${encodeURIComponent(id)}/sign-out`, {}),

    // -- Playback (Now playing, History, Encoders, Background jobs; same envelope rules) --

    /** `{ items: [Session], created, ended, admission, engine, cluster }` — live playback sessions, oldest first. */
    listSessions: () => envelopeRequest('GET', '/api/media-server/sessions'),

    /** Ends a playback session (its player hears `session.ended` with reason `admin`). */
    endSession: (id) => envelopeRequest('DELETE', `/api/media-server/sessions/${encodeURIComponent(id)}`),

    /** `{ items, total, skip, take, profiles, devices }` for `{ userId, deviceId, itemId, from, to, skip, take }`, newest first. */
    listHistory: (filters = {}) => {
        const query = new URLSearchParams();
        for (const [key, value] of Object.entries(filters)) {
            if (value !== undefined && value !== null && value !== '') query.set(key, String(value));
        }
        const suffix = query.toString();
        return envelopeRequest('GET', `/api/media-server/history${suffix ? `?${suffix}` : ''}`);
    },

    /** This server's playback encoders, self-tests, tone mappers, measured speeds and the cluster nodes' self-tests. */
    getEncoders: () => envelopeRequest('GET', '/api/media-server/encoders'),

    /** Forgets every encoder self-test and tone-mapper validation and runs them again in the background; `{ forgotten }`. */
    retestEncoders: () => envelopeRequest('POST', '/api/media-server/encoders/retest', {}),

    /** Background jobs (thumbnails, previews, resume frames): running, queued, disk per kind, failures, settings. */
    getJobs: () => envelopeRequest('GET', '/api/media-server/jobs'),

    /** Pauses background jobs (saved as the `mediaJobsPaused` setting); resolves the same shape as `getJobs`. */
    pauseJobs: () => envelopeRequest('POST', '/api/media-server/jobs/pause', {}),

    /** Resumes background jobs; resolves the same shape as `getJobs`. */
    resumeJobs: () => envelopeRequest('POST', '/api/media-server/jobs/resume', {}),

    /** Queues every failed background job again (attempts reset); resolves `{ retried, jobs }` (`jobs` = the `getJobs` shape). */
    retryFailedJobs: () => envelopeRequest('POST', '/api/media-server/jobs/retry-failed', {}),

    /** Watch-history import: `{ sources:[{ source, name, configured, mappedAccounts, schedule, lastRun }], run }`. */
    getWatchImport: () => envelopeRequest('GET', '/api/media-server/watch-import'),

    /** A source's accounts and the Snacks profiles: `{ serverId, users, profiles }` (asks Plex or Jellyfin). */
    getWatchImportUsers: (source) => envelopeRequest('GET', `/api/media-server/watch-import/${encodeURIComponent(source)}/users`),

    /** Starts a preview (nothing written); resolves the run. `body` = `{ users:[{ sourceUserId, playerUserId } | { sourceUserId, create }] }`. */
    previewWatchImport: (source, body) => envelopeRequest('POST', `/api/media-server/watch-import/${encodeURIComponent(source)}/preview`, body),

    /** Starts an import (creates the profiles to create first); resolves the run. Same body, `create` with a `password`. */
    runWatchImport: (source, body) => envelopeRequest('POST', `/api/media-server/watch-import/${encodeURIComponent(source)}/import`, body),

    /** The current or last run. */
    getWatchImportRun: () => envelopeRequest('GET', '/api/media-server/watch-import/run'),

    /** Saves a source's scheduled sync: `{ enabled, intervalHours }`. */
    saveWatchImportSchedule: (source, body) => envelopeRequest('PUT', `/api/media-server/watch-import/${encodeURIComponent(source)}/schedule`, body),
};
