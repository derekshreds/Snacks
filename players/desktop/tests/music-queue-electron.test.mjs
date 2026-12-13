// Real album, artist and Now Playing screens with a silent audio stream on the loopback media API.
import test from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createRequire } from 'node:module';
import { openApp, until } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');
const { findFfmpeg } = require('./shell-fixtures/media.cjs');

function addMusic(api) {
  const artist = { type: 'artist', id: 900, title: 'The Band' };
  const albums = ['First', 'Second'].map((title, i) => ({ type: 'album', id: 901 + i, title, parent: artist }));
  const topTracks = [];
  for (const album of albums) {
    const tracks = [1, 2].map((index) => ({
      type: 'track', id: album.id * 10 + index, title: `${album.title} ${index}`, index, durationSeconds: 60,
      parent: album, grandparent: artist, artistName: artist.title,
    }));
    api.items.set(album.id, { ...album, tracks });
    topTracks.push(tracks[1]);
  }
  api.items.set(artist.id, { ...artist, albums, topTracks });
  const silence = execFileSync(findFfmpeg(), ['-v', 'error', '-f', 'lavfi', '-i', 'anullsrc=r=22050:cl=mono', '-t', '60', '-f', 'mp3', 'pipe:1']);
  const route = api.auth.override;
  api.auth.override = (req, res, url) => {
    if (url.pathname.endsWith('/search')) {
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ groups: [{ type: 'track', items: topTracks }] }));
      return true;
    }
    if (!/\/items\/90[12][12]\/stream$/.test(url.pathname)) return route(req, res, url);
    res.writeHead(200, { 'Content-Type': 'audio/mpeg', 'Content-Length': silence.length });
    res.end(silence);
    return true;
  };
}

test('song, album and artist queue actions keep the current song and update Up next', async (t) => {
  const api = createMediaApi();
  if (!api) return t.skip('ffmpeg is needed to generate the synthetic test media');
  addMusic(api);
  await api.start();
  t.after(() => api.stop());
  const app = await openApp(api);
  t.after(() => app.close());
  const { page } = app;
  page.setDefaultTimeout(8000);
  const visit = (hash) => page.evaluate((target) => { location.hash = target; }, hash);
  const choose = (name) => page.getByRole('menuitem', { name, exact: true }).click();
  const state = () => page.evaluate(async () => {
    const { music } = await import('/js/music/player.js');
    return { status: music.status, position: music.position, current: music.track?.title, upcoming: music.queue.upcoming.map((e) => e.track.title) };
  });

  await visit('#/album/901');
  await page.locator('[data-focus-key="album:play"]').click();
  await until(async () => (await state()).position > 0, { label: 'the first song playing' });
  await page.evaluate(async () => (await import('/js/music/player.js')).music.pause());
  const paused = await state();
  assert.equal(paused.current, 'First 1');
  assert.equal(paused.status, 'paused');
  assert.deepEqual(paused.upcoming, ['First 2']);

  await visit('#/album/902');
  const row = page.locator('.track-row').filter({ hasText: 'Second 1' });
  await row.hover();
  await row.getByTitle('Add to queue').click();
  await page.locator('.track-row').filter({ hasText: 'Second 2' }).hover();
  await page.getByLabel('Play next: Second 2').click();
  assert.deepEqual(await state(), { ...paused, upcoming: ['Second 2', 'First 2', 'Second 1'] });

  await page.locator('[data-focus-key="album:queue"]').click();
  await choose('Play next');
  await visit('#/artist/900');
  await page.locator('[data-focus-key="artist:queue"]').click();
  await choose('Add to queue');
  const upcoming = ['Second 1', 'Second 2', 'Second 2', 'First 2', 'Second 1', 'First 2', 'Second 2'];
  assert.deepEqual(await state(), { ...paused, upcoming });

  await visit('#/now-playing?queue=1');
  await page.locator('.queue-row').first().waitFor();
  const visible = await page.locator('.queue-row .queue-title').allTextContents();
  assert.deepEqual(visible, upcoming.slice(0, visible.length));
  await page.evaluate(async () => (await import('/js/music/player.js')).music.next());
  await until(async () => (await state()).current === 'Second 1', { label: 'the requested next track' });
  assert.equal(await page.locator('.np-context-link').innerText(), 'Second');

  // A card needs an async lookup. Closing the player during it must not restart playback.
  api.items.set(903, { ...api.items.get(902), id: 903 });
  await page.evaluate(async () => {
    const { music, queueItem } = await import('/js/music/player.js');
    const pending = queueItem({ type: 'album', id: 903, title: 'Another' });
    await Promise.resolve();
    music.close();
    await pending;
  });
  assert.equal((await state()).current, undefined);

  await visit('#/search?q=Second');
  const song = page.locator('[data-focus-key="search-track:9022"]');
  await song.click({ button: 'right' });
  await choose('Add to queue');
  await until(async () => (await state()).position > 0, { label: 'the search result playing' });
  assert.equal((await state()).current, 'Second 2');
  assert.deepEqual((await state()).upcoming, []);

  // A locally available single must not jump ahead of the album lookup requested before it.
  api.items.set(904, { ...api.items.get(901), id: 904 });
  await page.evaluate(async () => {
    const { music, queueItem } = await import('/js/music/player.js');
    await Promise.all([queueItem({ type: 'album', id: 904, title: 'First' }), queueItem(music.track)]);
  });
  assert.deepEqual((await state()).upcoming, ['First 1', 'First 2', 'Second 2']);
});
