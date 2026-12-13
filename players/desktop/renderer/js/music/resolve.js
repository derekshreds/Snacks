// Turns an album / artist / track into a playable track list + "Playing from" context. DOM-free.
//
//   track   → its album, starting at that track (so Next/Previous follow the album)
//   album   → every track in album order
//   artist  → top tracks (Play), or every track of their albums plus their top songs from other
//             albums (appearances, features) for Shuffle (`all`)
//
// loadItem(id, signal) returns the item detail (GET /items/{id}).

const ARTIST_ALBUM_LIMIT = 12;

function isAbort(error) {
  return error?.name === 'AbortError';
}

export function createResolver({ loadItem }) {
  async function album(id, signal) {
    const detail = await loadItem(id, signal);
    return {
      tracks: Array.isArray(detail?.tracks) ? detail.tracks : [],
      context: { type: 'album', id, title: detail?.title ?? '' },
    };
  }

  async function artist(item, { signal, all = false } = {}) {
    const detail = await loadItem(item.id, signal);
    const context = { type: 'artist', id: item.id, title: detail?.title ?? item.title ?? '' };
    const albums = Array.isArray(detail?.albums) ? detail.albums : [];
    const top = Array.isArray(detail?.topTracks) ? detail.topTracks : [];
    if (all && albums.length) {
      const lists = await Promise.all(albums.slice(0, ARTIST_ALBUM_LIMIT).map((entry) => album(entry.id, signal).catch((error) => {
        if (isAbort(error)) throw error;
        return { tracks: [] };
      })));
      const tracks = lists.flatMap((list) => list.tracks);
      const seen = new Set(tracks.map((track) => track.id));
      const appearances = top.filter((track) => !seen.has(track.id));
      if (tracks.length) return { tracks: [...tracks, ...appearances], startIndex: 0, context };
    }
    if (top.length) return { tracks: top, startIndex: 0, context };
    if (albums[0]) {
      const first = await album(albums[0].id, signal);
      return { tracks: first.tracks, startIndex: 0, context };
    }
    return { tracks: [], startIndex: 0, context };
  }

  /** { tracks, startIndex, context } for any music item. */
  async function forItem(item, { signal, all = false } = {}) {
    if (!item || typeof item.id !== 'number') return { tracks: [], startIndex: 0, context: null };
    switch (item.type) {
      case 'track': {
        const albumId = item.parent?.id;
        if (!albumId) return { tracks: [item], startIndex: 0, context: null };
        try {
          const result = await album(albumId, signal);
          const at = result.tracks.findIndex((candidate) => candidate.id === item.id);
          return at >= 0
            ? { tracks: result.tracks, startIndex: at, context: result.context }
            : { tracks: [item], startIndex: 0, context: result.context };
        } catch (error) {
          if (isAbort(error)) throw error;
          return { tracks: [item], startIndex: 0, context: null };
        }
      }
      case 'album': {
        const result = await album(item.id, signal);
        return { tracks: result.tracks, startIndex: 0, context: result.context };
      }
      case 'artist':
        return artist(item, { signal, all });
      default:
        return { tracks: [], startIndex: 0, context: null };
    }
  }

  /** Queue a song by itself. Only a normal Play expands a song into its album. */
  async function forQueue(item, { signal } = {}) {
    if (!item || typeof item.id !== 'number' || item.available === false) return [];
    if (item.type === 'track') return [item];
    if (item.type !== 'album' && item.type !== 'artist') return [];
    const field = item.type === 'album' ? 'tracks' : 'topTracks';
    const detail = Array.isArray(item[field]) ? item : await loadItem(item.id, signal);
    return (detail?.[field] ?? []).filter((track) => track.available !== false);
  }

  return { forItem, forQueue, album };
}
