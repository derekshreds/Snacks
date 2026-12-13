// Context menus for music (right-click, TV long-press OK, "more" buttons).
//   openTrackMenu(track, anchor, { onPlay })   Play · Play next · Add to queue · Go to album/artist
//   openAlbumMenu(album, anchor)               Play · Shuffle · Play next · Add to queue · Go to artist
//   openArtistMenu(artist, anchor)             Play · Shuffle · queue top songs

import { html } from '../core/render.js';
import { openMenu } from '../components/menu.js';
import { playItem, queueItem } from './player.js';

const go = (hash) => () => {
  location.hash = hash;
};

function header(title, subtitle) {
  return html`<div class="menu-header"><div class="menu-header-name">${title}</div>${subtitle ? html`<div class="menu-header-meta">${subtitle}</div>` : ''}</div>`;
}

function queueActions(item, topSongs = false) {
  const disabled = item.available === false;
  return [
    { label: topSongs ? 'Play top songs next' : 'Play next', icon: 'next', disabled, onSelect: () => queueItem(item, { next: true }) },
    { label: topSongs ? 'Add top songs to queue' : 'Add to queue', icon: 'queue', disabled, onSelect: () => queueItem(item) },
  ];
}

export function openQueueMenu(item, anchor) {
  return openMenu({
    anchor,
    label: 'Queue',
    header: item.type === 'artist' ? header('Top songs', item.title) : undefined,
    items: queueActions(item),
    align: 'start',
  });
}

export function openTrackMenu(track, anchor, { onPlay } = {}) {
  const album = track.parent;
  const artist = track.grandparent;
  const items = [
    { label: 'Play', icon: 'play', onSelect: () => (onPlay ? onPlay(track) : playItem(track)) },
    ...queueActions(track),
  ];
  if (album?.id || artist?.id) items.push({ kind: 'separator' });
  if (album?.id && location.hash !== `#/album/${album.id}`) items.push({ label: 'Go to album', icon: 'music', onSelect: go(`#/album/${album.id}`) });
  if (artist?.id && artist.title !== 'Various Artists') items.push({ label: 'Go to artist', icon: 'user', onSelect: go(`#/artist/${artist.id}`) });
  return openMenu({ anchor, label: track.title, header: header(track.title, track.artistName ?? artist?.title), items, align: 'start' });
}

export function openAlbumMenu(album, anchor) {
  const artist = album.parent;
  const items = [
    { label: 'Play', icon: 'play', onSelect: () => playItem(album, { shuffle: false }) },
    { label: 'Shuffle', icon: 'shuffle', onSelect: () => playItem(album, { shuffle: true }) },
    ...queueActions(album),
  ];
  if (artist?.id && artist.title !== 'Various Artists') {
    items.push({ kind: 'separator' }, { label: 'Go to artist', icon: 'user', onSelect: go(`#/artist/${artist.id}`) });
  }
  return openMenu({ anchor, label: album.title, header: header(album.title, artist?.title), items, align: 'start' });
}

export function openArtistMenu(artist, anchor) {
  const items = [
    { label: 'Play top songs', icon: 'play', onSelect: () => playItem(artist, { shuffle: false }) },
    { label: 'Shuffle all', icon: 'shuffle', onSelect: () => playItem(artist, { shuffle: true }) },
    ...queueActions(artist, true),
  ];
  return openMenu({ anchor, label: artist.title, header: header(artist.title), items, align: 'start' });
}
