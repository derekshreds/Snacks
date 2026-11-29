// `npm run demo`: an isolated, loopback-only Snacks server with the media server on, real-title demo metadata
// (demo/fixtures, served by the server's demo fixture provider) over synthetic media, and the player signed in.
//
//   npm run demo                       prepare (the first run takes a few minutes), then open the player;
//                                      closing the player stops the server
//   npm run demo -- --server-only      prepare, then keep the server running until Ctrl-C (for `npm start`, tests/ui)
//   npm run demo -- --reset            start from an empty server state (database, accounts, progress, player profile)
//   npm run demo -- --refresh-media    regenerate the synthetic media
//
//   SNACKS_DEMO_PORT=17667             loopback port of the demo server
//   SNACKS_DEMO_WINDOW=hidden          hidden | offscreen player window (automation only)
//   SNACKS_SERVER_PROJECT=…            the Snacks server project (default ../../Snacks/Snacks.csproj: this repo's)
//   SNACKS_DEMO_FFMPEG=…               ffmpeg to use (default: that checkout's bundled one, else FFMPEG_PATH, else PATH)
//
// Everything mutable lives in .demo/. No SNACKS_* variable of the caller reaches the server or the player.
import { spawn, execFileSync } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { once } from 'node:events';
import { access, chmod, lstat, mkdir, open, readFile, readdir, realpath, rm, writeFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { prepareMedia, resolveTools } from './demo-media.mjs';
import { createStopper } from './demo-process.mjs';
import { seedPlayerPrefs, PREVIEWS_NOTE } from './demo-prefs.mjs';

const require = createRequire(import.meta.url);
const root = fileURLToPath(new URL('..', import.meta.url));
const demo = path.join(root, '.demo');
const LAYOUT = 2;                                   // .demo layout; older layouts (the SnacksPlayer.Host era) are cleared
const PASSWORD = 'Snacks-demo-only-2026';           // isolated, loopback-only sample accounts; never a production credential
const ADMIN = 'demo-admin';                         // control-panel login (parental controls and PINs need sign-in on)
const LIBRARIES = [['Movies', 'video', 'Movies'], ['TV Shows', 'video', 'TV'], ['Music', 'music', 'Music']];
const OPTIONS = new Set(['--server-only', '--reset', '--refresh-media']);
const WORK_MARKER = '.snacks-demo';                // written into .demo/work: nothing is deleted from a work folder without it
const { posix: POSIX, stop } = createStopper();

const options = new Set(process.argv.slice(2));
for (const option of options) if (!OPTIONS.has(option)) throw Error(`Unknown option ${option}. Use --server-only, --reset or --refresh-media.`);
const port = Number(process.env.SNACKS_DEMO_PORT || 17667);
if (!Number.isInteger(port) || port < 1024 || port > 65535) throw Error('SNACKS_DEMO_PORT must be a port from 1024 to 65535.');
const windowMode = process.env.SNACKS_DEMO_WINDOW || '';
if (windowMode && !['hidden', 'offscreen'].includes(windowMode)) throw Error('SNACKS_DEMO_WINDOW must be hidden or offscreen.');
const origin = `http://127.0.0.1:${port}`;
const apiKey = randomBytes(32).toString('hex');     // per run, never printed; the server gets it through its environment

const children = new Set();
let server = null, player = null, shuttingDown = null;
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
const exists = file => access(file).then(() => true, () => false);
const track = child => { children.add(child); return () => children.delete(child); };

// ── process control ───────────────────────────────────────────────────────────────────────────────────────────────
// Helpers and the server run in their own process group on POSIX (`detached`), so stopping one ends everything it started
// — the playback matrix generator's ffmpeg, the server's playback ffmpeg — even when its parent died first. On Windows a
// tree is ended with `taskkill /T /F` (a child's kill there is TerminateProcess, which orphans grandchildren). stop() is
// scripts/demo-process.mjs's, tested for both platforms (tests/demo-process.test.mjs).
function run(command, args, env) {
  return new Promise((resolve, reject) => {
    const child = spawn(command, args, { cwd: root, stdio: ['ignore', 'inherit', 'inherit'], shell: false, env, detached: POSIX });
    child.ownGroup = POSIX;
    const release = track(child);
    child.once('error', error => { release(); reject(error); });
    child.once('exit', code => { release(); code === 0 ? resolve() : reject(Error(`${path.basename(command)} exited ${code}`)); });
  });
}

/** PIDs below `pid` with their command names (POSIX `ps`; empty on Windows, where `taskkill /T` ends the tree). */
function descendants(pid) {
  if (!POSIX || !pid) return [];
  let rows;
  try { rows = execFileSync('ps', ['-axo', 'pid=,ppid=,comm='], { encoding: 'utf8' }).split('\n'); } catch { return []; }
  const below = new Map(), names = new Map();
  for (const row of rows) {
    const [child, parent, ...command] = row.trim().split(/\s+/);
    if (!Number(child) || !Number(parent)) continue;
    below.set(Number(parent), [...(below.get(Number(parent)) || []), Number(child)]);
    names.set(Number(child), path.basename(command.join(' ')));
  }
  const found = [], pending = [pid];
  while (pending.length) for (const child of below.get(pending.pop()) || []) { found.push({ pid: child, name: names.get(child) }); pending.push(child); }
  return found;
}

/** The command name of `pid` now (POSIX), or null when it is gone. */
function commandOf(pid) {
  try { return path.basename(execFileSync('ps', ['-o', 'comm=', '-p', String(pid)], { encoding: 'utf8' }).trim()) || null; } catch { return null; }
}


/** Ends the server's playback sessions through the admin API, so it stops their ffmpeg itself (best effort, a few seconds). */
async function endSessions() {
  if (!server || server.exitCode !== null) return;
  try {
    const { items = [] } = await request('GET', '/api/media-server/sessions', { admin: true, timeout: 3000 });
    await Promise.all(items.map(item => request('DELETE', `/api/media-server/sessions/${encodeURIComponent(item.sessionId)}`,
                                               { admin: true, ok: [204, 404], timeout: 3000 }).catch(() => {})));
  } catch { /* the media server is off or the server is not answering: the process stop below still ends everything */ }
}

/** Stops the player, every helper, then the server; playback ffmpeg left below the server is ended too. */
function shutdown() {
  shuttingDown ??= (async () => {
    await stop(player, 'SIGTERM');
    await Promise.all([...children].map(child => stop(child, 'SIGTERM')));
    await endSessions();
    const below = descendants(server?.pid);
    // POSIX: SIGINT to the server's group (a graceful stop); Windows: its whole tree with taskkill (stop()).
    await stop(server, 'SIGINT');
    // Anything that left the server's group: only playback ffmpeg/ffprobe still running under the PID it had (PID reuse).
    for (const { pid, name } of below) {
      if (/^ff(mpeg|probe)/.test(name || '') && commandOf(pid) === name) { try { process.kill(pid, 'SIGKILL'); } catch { /* gone */ } }
    }
  })();
  return shuttingDown;
}
for (const name of ['SIGINT', 'SIGTERM', 'SIGHUP']) process.once(name, () => { void shutdown().then(() => process.exit(0)); });

// ── HTTP ──────────────────────────────────────────────────────────────────────────────────────────────────────────
async function request(method, endpoint, { body, token, admin = false, ok = [200, 201, 202, 204], timeout = 60000 } = {}) {
  const headers = { ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}),
                    ...(token ? { Authorization: `Bearer ${token}` } : {}), ...(admin ? { 'X-Api-Key': apiKey } : {}) };
  const response = await fetch(origin + endpoint, { method, headers, body: body !== undefined ? JSON.stringify(body) : undefined,
                                                    signal: AbortSignal.timeout(timeout) });
  const data = response.status === 204 ? null : await response.json().catch(() => null);
  if (!ok.includes(response.status)) {
    throw Error(`${method} ${endpoint.replace(/\?.*$/, '')} → ${response.status} ${data?.error || ''} ${data?.message || ''}`.trim());
  }
  return data;
}
const admin = (method, endpoint, body) => request(method, endpoint, { body, admin: true });

// ── .demo folder ──────────────────────────────────────────────────────────────────────────────────────────────────
/**
 * Every folder the runner writes or deletes in must be a real folder inside .demo — never a link (a `.demo/work` linked to
 * a real install's work folder would let a schema change delete that installation's media database). Checked again right
 * before every deletion.
 */
async function assertInside(...parts) {
  const folder = path.join(demo, ...parts);
  const info = await lstat(folder).catch(() => null);
  if (!info) return false;
  if (info.isSymbolicLink() || !info.isDirectory()) throw Error(`.demo/${parts.join('/')} must be a real folder inside .demo, not a link. Remove it and run again.`);
  if (!(await realpath(folder)).startsWith(await realpath(demo) + path.sep)) throw Error(`.demo/${parts.join('/')} resolves outside .demo.`);
  return true;
}

async function assertDemoFolders() {
  for (const parts of [['work'], ['work', 'config'], ['work', 'config', 'media-metadata'], ['work', 'transcode-cache'], ['player'], ['media'], ['server'], ['cache']]) {
    await assertInside(...parts);
  }
}

/** Deletes `parts` below .demo/work — only in a checked demo work folder carrying the runner's marker. */
async function removeFromWork(...parts) {
  await assertDemoFolders();
  if (!(await exists(path.join(demo, 'work', WORK_MARKER)))) throw Error('.demo/work carries no demo marker: refusing to delete anything in it.');
  await rm(path.join(demo, 'work', ...parts), { recursive: true, force: true });
}

async function prepareFolder() {
  await mkdir(demo, { recursive: true });
  if (await realpath(demo) !== path.resolve(demo)) throw Error('The isolated .demo directory must not redirect through a symlink.');
  await assertDemoFolders();
  const layoutFile = path.join(demo, 'layout.json');
  const layout = await readFile(layoutFile, 'utf8').then(JSON.parse, () => null);
  if (layout?.version !== LAYOUT) {
    // A demo made by an older runner (SnacksPlayer.Host, demo/seed.py): nothing in it is reusable.
    for (const name of ['server', 'work', 'media', 'cache', 'player', 'manifest.json', 'README.txt', 'server.log']) {
      await rm(path.join(demo, name), { recursive: true, force: true });
    }
    await writeFile(layoutFile, JSON.stringify({ version: LAYOUT }) + '\n');
  }
  if (options.has('--reset')) {
    await assertDemoFolders();
    if (await exists(path.join(demo, 'work')) && !(await exists(path.join(demo, 'work', WORK_MARKER)))
        && !(await readFile(path.join(demo, 'work', 'config', 'mediaserver.demo-schema'), 'utf8').then(() => true, () => false))) {
      throw Error('.demo/work carries no demo marker: refusing to delete it.');
    }
    for (const name of ['work', 'player']) await rm(path.join(demo, name), { recursive: true, force: true });
  }
  // The demo's own work folder: made here, or one an earlier runner made (layout 2 carries its schema stamp).
  await mkdir(path.join(demo, 'work'), { recursive: true });
  await assertDemoFolders();
  const marker = path.join(demo, 'work', WORK_MARKER);
  if (!(await exists(marker))) await writeFile(marker, 'Made by SnacksPlayer scripts/demo.mjs: an isolated demo work folder.\n');
}

/**
 * The media schema the server will create: its one InitialCreate migration id plus a hash of the model snapshot. A demo
 * database made for another schema is deleted (with what is derived from it), so a schema change never leaves the demo
 * on a database the server cannot open. The media server only has one InitialCreate, regenerated in place on change.
 */
async function mediaSchemaKey(snacksRepo) {
  const migrations = path.join(snacksRepo, 'Snacks', 'MediaServer', 'Data', 'Migrations');
  const files = (await readdir(migrations)).sort();
  const initial = files.filter(name => /_InitialCreate\.cs$/.test(name));
  const snapshot = files.find(name => /ModelSnapshot\.cs$/.test(name));
  if (!initial.length || !snapshot) throw Error(`No media server migrations in ${migrations}.`);
  const hash = createHash('sha256').update(await readFile(path.join(migrations, snapshot))).digest('hex').slice(0, 16);
  return `${initial.map(name => name.replace(/\.cs$/, '')).join('+')}#${hash}`;
}

async function checkMediaSchema(key) {
  const config = path.join(demo, 'work', 'config');
  const stamp = path.join(config, 'mediaserver.demo-schema');
  const recorded = await readFile(stamp, 'utf8').then(value => value.trim(), () => null);
  if (recorded === key) return false;
  const database = path.join(config, 'mediaserver.db');
  if (recorded !== null || await exists(database)) console.log('The media server schema changed: starting the demo from a new media database.');
  for (const name of ['mediaserver.db', 'mediaserver.db-wal', 'mediaserver.db-shm', 'mediaserver.db-journal', 'media-metadata', 'demo-setup.json']) {
    await removeFromWork('config', name);
  }
  await removeFromWork('transcode-cache');
  await assertInside('player');
  await rm(path.join(demo, 'player'), { recursive: true, force: true });     // its sign-ins belong to the old database
  return true;
}

// ── server setup through the admin API ────────────────────────────────────────────────────────────────────────────
async function waitForServer() {
  for (let attempt = 0; attempt < 240; attempt++) {
    if (server.exitCode !== null) throw Error('The demo server exited. See .demo/server.log.');
    try { if ((await fetch(origin + '/api/health', { signal: AbortSignal.timeout(1000) })).ok) return; } catch { /* starting */ }
    await wait(500);
  }
  throw Error('The demo server did not start within 2 minutes. See .demo/server.log.');
}

async function enableMediaServer() {
  await admin('POST', '/api/queue/paused', { paused: true });       // the demo never encodes the library
  const { settings } = await admin('GET', '/api/media-server/settings');
  if (!settings.enabled) await admin('PUT', '/api/media-server/settings', { ...settings, enabled: true });
  for (let attempt = 0; attempt < 120; attempt++) {
    const status = await admin('GET', '/api/media-server/status');
    if (status.state === 'on') return;
    if (status.state === 'error') throw Error(`The media server could not start: ${status.error || status.reason}`);
    await wait(500);
  }
  throw Error('The media server did not start.');
}

async function indexLibraries() {
  const requested = Date.now() - 2000;
  const known = (await admin('GET', '/api/media-server/libraries')).items;
  const ids = [];
  for (const [name, kind, folder] of LIBRARIES) {
    const existing = known.find(library => library.name === name);
    if (existing) {
      await admin('POST', `/api/media-server/libraries/${existing.id}/scan`, {});
      ids.push(existing.id);
    } else {
      ids.push((await admin('POST', '/api/media-server/libraries', { name, kind, folders: [path.join(demo, 'media', folder)] })).library.id);
    }
  }
  let last = '', settledAt = 0;
  for (let attempt = 0; attempt < 1200; attempt++) {
    const scans = await Promise.all(ids.map(async id => (await admin('GET', `/api/media-server/libraries/${id}/status`)).scan));
    const catalog = await admin('GET', '/api/media-server/catalog/status');
    const scanned = scans.every(scan => scan.state === 'idle' && scan.probePending === 0 && scan.completedAt && Date.parse(scan.completedAt) >= requested);
    const matcher = catalog.matcher?.state;
    const matched = (catalog.counts?.matched ?? 0) + (catalog.counts?.manual ?? 0);
    const pendingEpisodes = catalog.counts?.pendingEpisodes ?? 0;
    const line = `  indexing: ${scans.map(scan => scan.state).join(' · ')} · matched ${matched}/20${pendingEpisodes ? ` · ${pendingEpisodes} episodes pending` : ''}`;
    if (line !== last) { console.log(line); last = line; }
    if (scanned && matched >= 20 && (matcher === 'idle' || matcher === 'unavailable')) {
      settledAt ||= Date.now();
      // Episode titles and stills follow their show's match; give them a moment, never forever.
      if (pendingEpisodes === 0 || Date.now() - settledAt > 30000) return;
    } else {
      settledAt = 0;
    }
    await wait(500);
  }
  throw Error('The demo libraries did not finish indexing within 10 minutes. See .demo/server.log.');
}

async function enableControlPanelSignIn() {
  const current = await admin('GET', '/api/auth/config');
  if (current?.enabled) return;
  const saved = await admin('POST', '/api/auth/config', { enabled: true, username: ADMIN, password: PASSWORD });
  if (!saved?.success) throw Error(`Control-panel sign-in could not be enabled: ${saved?.error || 'unknown error'}`);
}

/** Creates the two demo profiles when missing; returns whether `demo` was new (then its viewing state is seeded). */
async function createAccounts() {
  const players = (await admin('GET', '/api/media-server/players')).items;
  const created = [];
  const create = async body => {
    if (players.some(player => player.username === body.username)) return;
    await admin('POST', '/api/media-server/players', { ...body, password: PASSWORD });
    created.push(body.username);
  };
  await create({ username: 'demo', displayName: 'Demo', isHouseholdProfile: true, avatarColor: '#e0663a' });
  await create({ username: 'family', displayName: 'Family', isHouseholdProfile: true, avatarColor: '#2bb673', pin: '2468',
                 maxMovieRank: 'PG-13', maxTvRank: 'TV-14', allowUnrated: false });
  return created.includes('demo');
}

/** A believable Home for `demo`: two titles and an episode in progress, a watched episode, three titles in My List. */
async function seedViewingState() {
  const login = await request('POST', '/api/media/v1/auth/login', { body: { username: 'demo', password: PASSWORD, deviceName: 'Demo setup', platform: 'node' } });
  const token = login.accessToken;
  try {
    const call = (method, endpoint, body) => request(method, `/api/media/v1${endpoint}`, { body, token });
    const byTitle = async type => new Map((await call('GET', `/items?type=${type}&take=200`)).items.map(item => [item.title, item]));
    const movies = await byTitle('movie');
    const shows = await byTitle('show');
    const episode = async (show, season, number) => {
      const seasonItem = (await call('GET', `/items/${shows.get(show).id}`)).seasons.find(entry => entry.index === season);
      return (await call('GET', `/items/${seasonItem.id}`)).episodes.find(entry => entry.index === number);
    };
    await call('PUT', `/items/${movies.get('Dune: Part Two').id}/state`, { positionSeconds: 71 });
    await call('POST', `/items/${(await episode('Severance', 1, 1)).id}/watched`);
    await call('POST', `/items/${(await episode('The Last of Us', 1, 1)).id}/watched`);
    await call('PUT', `/items/${(await episode('The Last of Us', 1, 2)).id}/state`, { positionSeconds: 21 * 60 + 14 });
    await call('PUT', `/items/${movies.get('Spirited Away').id}/state`, { positionSeconds: 52 * 60 + 10 });
    for (const item of [movies.get('Arrival'), shows.get('Andor'), shows.get('Dark')]) await call('PUT', `/items/${item.id}/state`, { inMyList: true });
  } finally {
    // Sign-out takes the device's refresh token: the setup device does not stay signed in.
    await request('POST', '/api/media/v1/auth/logout', { token: login.refreshToken, ok: [200, 204] }).catch(() => {});
  }
}

async function writeNotes() {
  const notes = path.join(demo, 'README.txt');
  await writeFile(notes, [
    'Isolated Snacks demo (loopback only)',
    `Server and control panel: ${origin}  (control-panel login: ${ADMIN})`,
    'Player accounts (household profiles):',
    '  demo    unrestricted, signed in automatically',
    '  family  PIN 2468, movies up to PG-13, TV up to TV-14, unrated titles hidden',
    `Password for all three: ${PASSWORD}  (demo-only)`,
    'Real metadata and artwork (TMDB, MusicBrainz / Cover Art Archive); every media file is synthetic.',
    PREVIEWS_NOTE,
    'Close the player to stop this server.', '',
  ].join('\n'), { mode: 0o600 });
  await chmod(notes, 0o600);
}

// ── main ──────────────────────────────────────────────────────────────────────────────────────────────────────────
try {
  try {
    if ((await fetch(origin + '/api/health', { signal: AbortSignal.timeout(500) })).ok) {
      throw Error(`Port ${port} is already in use. Close the previous demo or choose SNACKS_DEMO_PORT.`);
    }
  } catch (error) { if (error.message.startsWith('Port ')) throw error; }

  const tools = await resolveTools(root);
  await prepareFolder();
  await prepareMedia({ root, demo, ffmpeg: tools.ffmpeg, snacksRepo: tools.snacksRepo, env: tools.env, track, force: options.has('--refresh-media') });

  console.log('Publishing the Snacks server …');
  await run('dotnet', ['publish', tools.serverProject, '-c', 'Release', '--disable-build-servers', '--nologo', '-v', 'minimal',
                       '-p:UseAppHost=false', '-o', path.join(demo, 'server')], tools.env);

  const schema = await mediaSchemaKey(tools.snacksRepo);
  await checkMediaSchema(schema);
  const config = path.join(demo, 'work', 'config');
  await mkdir(config, { recursive: true });
  // The transcoder side stays idle: no cluster, no auto-scan, a paused queue.
  await writeFile(path.join(config, 'cluster.json'), JSON.stringify({ enabled: false, role: 'standalone' }));
  await writeFile(path.join(config, 'autoscan.json'), JSON.stringify({ enabled: false, queuePaused: true, directories: [] }));

  const log = await open(path.join(demo, 'server.log'), 'w');
  server = spawn('dotnet', [path.join(demo, 'server', 'Snacks.dll')], {
    cwd: path.join(demo, 'server'), stdio: ['ignore', log.fd, log.fd], detached: POSIX,
    env: {
      ...tools.env, ASPNETCORE_ENVIRONMENT: 'Production', ASPNETCORE_URLS: origin, DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_NOLOGO: '1',
      SNACKS_WORK_DIR: path.join(demo, 'work'), SNACKS_ALLOW_ALL_PATHS: 'true', SNACKS_API_KEY: apiKey,
      SNACKS_DEMO_MODE: '1', SNACKS_DEMO_FIXTURES: path.join(root, 'demo'),
      ...(path.isAbsolute(tools.ffmpeg) ? { FFMPEG_PATH: tools.ffmpeg } : {}),
      ...(path.isAbsolute(tools.ffprobe) ? { FFPROBE_PATH: tools.ffprobe } : {}),
    },
  });
  server.ownGroup = POSIX;
  await log.close();
  console.log(`Starting the demo server on ${origin} …`);
  await waitForServer();
  await enableMediaServer();
  await indexLibraries();
  await enableControlPanelSignIn();
  const fresh = await createAccounts();
  if (fresh) await seedViewingState();
  await writeFile(path.join(config, 'mediaserver.demo-schema'), schema + '\n');
  await writeNotes();
  console.log(`Demo ready on ${origin}: 10 movies, 10 shows (${fresh ? 'new' : 'kept'} accounts and progress), 10 albums. Accounts: .demo/README.txt`);

  if (options.has('--server-only')) {
    console.log('Server only: press Ctrl-C to stop it.');
    await once(server, 'exit');
  } else {
    const vendor = path.join(root, 'renderer', 'vendor');
    if (!(await exists(path.join(vendor, 'hls.min.js'))) || !(await exists(path.join(vendor, 'lit-html', 'lit-html.js')))) {
      await run(process.execPath, [path.join(root, 'scripts', 'prepare-assets.mjs')], tools.env);
    }
    // A new player profile starts with previews off (the demo's clips are synthetic, scripts/demo-prefs.mjs).
    await mkdir(path.join(demo, 'player'), { recursive: true, mode: 0o700 });
    await assertInside('player'); // never writes through a link
    await seedPlayerPrefs(path.join(demo, 'player'));
    console.log(PREVIEWS_NOTE);
    player = spawn(require('electron'), [root], {
      cwd: root, stdio: 'inherit',
      env: { ...tools.env, SNACKS_PLAYER_DATA_DIR: path.join(demo, 'player'), SNACKS_PLAYER_DEMO_SERVER_URL: origin,
             SNACKS_PLAYER_DEMO_USERNAME: 'demo', SNACKS_PLAYER_DEMO_PASSWORD: PASSWORD,
             ...(windowMode ? { SNACKS_PLAYER_WINDOW: windowMode } : {}) },
    });
    const [code] = await once(player, 'exit');
    if (code) process.exitCode = code;
  }
} catch (error) {
  console.error(`Demo failed: ${error.message}`);
  process.exitCode = 1;
} finally {
  await shutdown();
}
