// Route table: every route of the player's UI, the person and episode pages included.
// Each view lives at its final path (views/<name>.js), loaded on first visit.
//
// Route meta:
//   chrome  'app' (top bar + dock) | 'bare' (full screen: connect, profiles, now playing)
//   topbar  'overlay' (transparent over a hero, solid after scrolling) | 'solid'
//   tab     which top-bar tab is highlighted ('search' highlights the Search button)
//   phase   'any' = reachable before a profile is active (connect, profiles)
//   props   static props passed to the view as ctx.props

export const routes = [
  { name: 'home', path: '/home', tab: 'home', topbar: 'overlay', load: () => import('../views/home.js') },
  { name: 'movies', path: '/movies', tab: 'movies', props: { type: 'movie' }, load: () => import('../views/browse.js') },
  { name: 'shows', path: '/shows', tab: 'shows', props: { type: 'show' }, load: () => import('../views/browse.js') },
  { name: 'movie', path: '/movie/:id', tab: 'movies', topbar: 'overlay', load: () => import('../views/movie.js') },
  { name: 'show', path: '/show/:id', tab: 'shows', topbar: 'overlay', load: () => import('../views/show.js') },
  { name: 'episode', path: '/episode/:id', tab: 'shows', topbar: 'overlay', load: () => import('../views/episode.js') },
  { name: 'person', path: '/person/:id', topbar: 'overlay', load: () => import('../views/person.js') },
  { name: 'search', path: '/search', tab: 'search', load: () => import('../views/search.js') },
  { name: 'mylist', path: '/list', tab: 'mylist', load: () => import('../views/mylist.js') },
  { name: 'music', path: '/music', tab: 'music', props: { tab: 'home' }, load: () => import('../views/music.js') },
  { name: 'music-albums', path: '/music/albums', tab: 'music', props: { tab: 'albums' }, load: () => import('../views/music.js') },
  { name: 'music-artists', path: '/music/artists', tab: 'music', props: { tab: 'artists' }, load: () => import('../views/music.js') },
  { name: 'album', path: '/album/:id', tab: 'music', topbar: 'overlay', load: () => import('../views/album.js') },
  { name: 'artist', path: '/artist/:id', tab: 'music', topbar: 'overlay', load: () => import('../views/artist.js') },
  { name: 'now-playing', path: '/now-playing', chrome: 'bare', load: () => import('../views/now-playing.js') },
  { name: 'settings', path: '/settings', load: () => import('../views/settings.js') },
  { name: 'welcome', path: '/welcome', load: () => import('../views/onboarding.js') },
  { name: 'profiles', path: '/profiles', chrome: 'bare', phase: 'any', load: () => import('../views/profiles.js') },
  { name: 'connect', path: '/connect', chrome: 'bare', phase: 'any', load: () => import('../views/connect.js') },
];

// Pages that render a skeleton until their first resource arrives, and that resource: a title, album, artist or episode
// reads /items/<id> (episode.js resolves its show from it), a person /people/<id>.
const SKELETON_FIRST = /^\/(movie|show|album|artist|episode|person)\/(\d+)(?:$|[/?])/;

/**
 * The store resource path (core/store.js resource()) a route's page waits on before its content, or null. main.js holds a
 * swap on it under reduced motion, where no fade covers a skeleton frame (title, album, artist, episode and person).
 */
export function skeletonResource(path) {
  const match = SKELETON_FIRST.exec(String(path ?? ''));
  if (!match) return null;
  const id = Number(match[2]);
  if (!Number.isSafeInteger(id) || id <= 0) return null;
  return match[1] === 'person' ? `/people/${id}` : `/items/${id}`;
}

/**
 * Where the app goes when a profile is in use after a commit (main.js enterApp): a guarded deep link first; with no route yet, Home;
 * from the connect step or the picker, Home only when the user ENTERS the app — a phase change into it, or another profile
 * (`entered`) — never on a commit of the profile already in use (a renewal's refresh while the in-app connect form or picker is
 * open: going Home then would pull the form out from under the user); else stay (null).
 */
export function entryTarget({ from, entered, intendedPath = null }) {
  if (intendedPath) return intendedPath;
  if (!from) return '/home';
  return (from === 'connect' || from === 'profiles') && entered ? '/home' : null;
}

/**
 * Whether a BACKGROUND navigation (a stream event's, a fetch's — never the user's own) may leave the current route: never off an
 * `'any'`-phase route — the picker or Connect, the designed ways out — where it would leave the user's pick (main.js's router
 * 'change' → abandonAsks) and undo a typed PIN. main.js's showServerDisabled and checkLibraries read it.
 */
export function backgroundRouteAllowed(current) {
  return current?.meta?.phase !== 'any';
}

/** Top-bar tabs in display order. */
export const tabs = [
  { id: 'home', label: 'Home', href: '#/home' },
  { id: 'movies', label: 'Movies', href: '#/movies' },
  { id: 'shows', label: 'TV Shows', href: '#/shows' },
  { id: 'music', label: 'Music', href: '#/music' },
  { id: 'mylist', label: 'My List', href: '#/list' },
];

/** Detail route for an ItemSummary/ItemRef (pure). */
export function hrefFor(item) {
  if (!item || typeof item.id !== 'number') return null;
  switch (item.type) {
    case 'movie': return `#/movie/${item.id}`;
    case 'show': return `#/show/${item.id}`;
    case 'season': return item.parent?.id ? `#/show/${item.parent.id}?season=${item.index ?? ''}` : null;
    case 'episode': return `#/episode/${item.id}`;
    case 'artist': return `#/artist/${item.id}`;
    case 'album': return `#/album/${item.id}`;
    case 'track': return item.parent?.id ? `#/album/${item.parent.id}` : null;
    default: return null;
  }
}

/** Person page link (cast rows). */
export function hrefForPerson(personId) {
  return typeof personId === 'number' ? `#/person/${personId}` : null;
}
