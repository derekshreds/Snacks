// Tree hygiene: no renderer module the app never loads, no export nothing reads, one isTv(), and only the
// hls.js build the player loads is vendored. Static checks over the source text (no imports, no DOM).
//   `npm test` runs scripts/prepare-assets.mjs first (pretest), so the vendor checks see what an installer would ship.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync, statSync, existsSync } from 'node:fs';
import { createHash } from 'node:crypto';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = fileURLToPath(new URL('../..', import.meta.url));
const at = (...parts) => path.join(ROOT, ...parts);
const rel = (file) => path.relative(ROOT, file).split(path.sep).join('/');
const walk = (dir) => readdirSync(dir).flatMap((name) => {
  const file = path.join(dir, name);
  return statSync(file).isDirectory() ? walk(file) : [file];
});
const read = (file) => readFileSync(file, 'utf8');

const RENDERER = walk(at('renderer', 'js')).filter((file) => file.endsWith('.js'));
// Everything that may read a renderer export: the renderer itself, the tests and the shell smoke page.
const READERS = [...RENDERER, ...walk(at('tests')).filter((file) => /\.(mjs|cjs|js)$/.test(file)), ...walk(at('electron', 'smoke'))];
const SOURCE = new Map(READERS.map((file) => [file, read(file)]));

// import … from '…', export … from '…', import '…', import('…') (static strings only; the app has no computed imports).
const SPECIFIER = /(?:import|export)\s[^'"`;]*?from\s*['"]([^'"]+)['"]|import\s*\(\s*['"`]([^'"`]+)['"`]\s*\)|import\s+['"]([^'"]+)['"]/g;

// Exports kept on purpose although no module or test names them.
const KEPT_EXPORTS = new Map([
  // Live checks read the decoded-sheet cache through import('/js/player/trickplay.js') (soak, leak, trickplay probes).
  ['renderer/js/player/trickplay.js:sheetCacheStats', 'read by live memory checks'],
]);

test('every renderer module is reachable from the app entry (index.html → js/main.js, static and dynamic imports)', () => {
  const html = read(at('renderer', 'index.html'));
  const entries = [...html.matchAll(/<script[^>]+src="([^"]+)"/g)].map((m) => at('renderer', m[1].replace(/^\.?\//, '')));
  assert.deepEqual(entries.map(rel), ['renderer/js/main.js']);
  const seen = new Set();
  const todo = [...entries];
  while (todo.length) {
    const file = todo.pop();
    if (seen.has(file)) continue;
    assert.ok(existsSync(file), `missing module ${rel(file)}`);
    seen.add(file);
    for (const m of read(file).matchAll(SPECIFIER)) {
      const specifier = m[1] ?? m[2] ?? m[3];
      if (specifier.startsWith('.') && specifier.endsWith('.js') && !specifier.includes('/vendor/')) todo.push(path.resolve(path.dirname(file), specifier));
    }
  }
  const unreachable = RENDERER.filter((file) => !seen.has(file)).map(rel);
  assert.deepEqual(unreachable, [], 'dead modules (views/stub.js was one)');
});

test('no renderer export is dead: each is named in another module or test, or used in its own module', () => {
  const dead = [];
  for (const file of RENDERER) {
    const text = SOURCE.get(file);
    const names = [...text.matchAll(/^export\s+(?:async\s+)?(?:function\*?|const|let|class)\s+([A-Za-z_$][\w$]*)/gm)].map((m) => m[1]);
    for (const m of text.matchAll(/^export\s*\{([^}]+)\}\s*;?\s*$/gm)) {
      for (const part of m[1].split(',')) {
        const name = part.trim().split(/\s+as\s+/).pop();
        if (name) names.push(name);
      }
    }
    for (const name of names) {
      const word = new RegExp(`(?<![\\w$])${name.replace(/\$/g, '\\$')}(?![\\w$])`, 'g');
      const elsewhere = [...SOURCE].some(([other, source]) => other !== file && word.test(source));
      const ownUses = (text.match(word) ?? []).length;
      const id = `${rel(file)}:${name}`;
      if (!elsewhere && ownUses <= 1 && !KEPT_EXPORTS.has(id)) dead.push(id);
    }
  }
  assert.deepEqual(dead, []);
  for (const id of KEPT_EXPORTS.keys()) {
    const [file, name] = id.split(':');
    assert.match(read(at(file)), new RegExp(`export function ${name}\\b`), `${id} is listed as kept but no longer exported`);
  }
});

test('TV mode has one definition: isTv() in core/ui-prefs.js (the focus engine keeps its own isTvMode, see ui-prefs.js)', () => {
  // A helper whose body reads html[data-tv] (keys.js's isTvMode only forwards to what main.js injects: isTv).
  const definitions = [];
  for (const file of RENDERER) {
    for (const m of SOURCE.get(file).matchAll(/^\s*(?:export\s+)?(?:const|let|var)\s+([A-Za-z_$][\w$]*)\s*=\s*\([^)]*\)\s*=>[^\n]*['"]data-tv['"]/gm)) definitions.push(`${rel(file)}:${m[1]}`);
    for (const m of SOURCE.get(file).matchAll(/^\s*(?:export\s+)?function\s+([A-Za-z_$][\w$]*)\s*\([^)]*\)\s*\{\s*return[^\n]*['"]data-tv['"]/gm)) definitions.push(`${rel(file)}:${m[1]}`);
  }
  assert.deepEqual(definitions.sort(), ['renderer/js/core/focus.js:isTvMode', 'renderer/js/core/ui-prefs.js:isTv']);
});

test('only the hls.js build the player loads is vendored, and the smoke page loads that one through the player\'s loader', () => {
  assert.match(read(at('renderer', 'js', 'player', 'hls-loader.js')), /import\('\.\.\/\.\.\/vendor\/hls\.min\.js'\)/);
  const shipped = at('renderer', 'vendor', 'hls.min.js');
  const sha = (file) => createHash('sha256').update(readFileSync(file)).digest('hex');
  assert.equal(sha(shipped), sha(at('node_modules', 'hls.js', 'dist', 'hls.min.js')), 'vendor/hls.min.js is the package\'s classic build');
  assert.equal(existsSync(at('renderer', 'vendor', 'hls.js')), false, 'renderer/vendor/hls.js/ (ESM build, worker, second copy) is not shipped');
  const vendor = readdirSync(at('renderer', 'vendor')).filter((name) => name.startsWith('hls')).sort();
  assert.deepEqual(vendor, ['hls.LICENSE.txt', 'hls.min.js']);
  const smoke = read(at('electron', 'smoke', 'smoke.mjs'));
  assert.match(smoke, /import\('\/js\/player\/hls-loader\.js'\)/);
  assert.doesNotMatch(smoke, /vendor\/hls\.js\//);
  for (const file of RENDERER) assert.doesNotMatch(SOURCE.get(file), /vendor\/hls\.js\//, rel(file));
});

test('the focus wiring is one module: main.js and the engine test\'s fixture both build it from core/focus-wiring.js', () => {
  const main = read(at('renderer', 'js', 'main.js'));
  const fixture = read(at('electron', 'smoke', 'focus-fixture.mjs'));
  for (const [name, text] of [['main.js', main], ['focus-fixture.mjs', fixture]]) {
    assert.match(text, /import \{ keysFocusEnv, routerFocus, swapWithFocus \} from '[./]*(?:\/js\/)?core\/focus-wiring\.js';/, `${name} imports the wiring`);
    assert.match(text, /\.\.\.keysFocusEnv\(\)/, `${name}: keys.configure takes the wiring's env`);
    assert.match(text, /focus: routerFocus\(/, `${name}: the router takes the wiring's focus adapter`);
    assert.match(text, /swapWithFocus\(outlet, /, `${name}: the swap parks focus through the wiring`);
    // No hand-made copy of what the wiring builds (the fixture used to mirror main.js by hand).
    for (const own of [/focusElement: \(element/, /focusZoneIndex: \(zoneKey/, /findFocusable: \(key/, /isActivatable: \(/, /capture: \(scope\) =>/, /beginVisit: \(\) =>/, /setNavigating\(true\)/]) {
      assert.doesNotMatch(text, own, `${name} builds no adapter of its own: ${own}`);
    }
  }
});

test('the player\'s controller rules are decided in player/controller-model.js and dispatched where player.js wires them', () => {
  // A tripwire for a dispatch line deleted or renamed, whitespace-insensitive (a reformat passes). What the call sites
  // pass and do is the behavioural net's: tests/player-wiring-electron.test.mjs and tests/player-link-electron.test.mjs
  // (the real app against a fake media API), which fail when a call site is broken.
  const raw = read(at('renderer', 'js', 'player', 'player.js'));
  const flat = (text) => text.replace(/\s+/g, ' ');
  const player = flat(raw);
  /** The body of a class member of player.js, from its two-space-indented header to its closing brace (whitespace folded). */
  const body = (header) => {
    const start = raw.indexOf(`\n  ${header}`);
    assert.ok(start >= 0, `player.js has ${header}`);
    const end = raw.indexOf('\n  }\n', start);
    return flat(raw.slice(start, end));
  };
  assert.match(player, /import \{ ?deviceChoice, userStateAction, releasePlan, stoppedCard, releasedPlay, offerCard, stallExcused, linkThroughput, stallStep, carrying, carriedCreate,? ?\} from '\.\/controller-model\.js';/);
  // One place for each rule: player.js no longer composes the primitives the model composes.
  for (const name of ['takenOver', 'resumePoint', 'nearEnd', 'carryTracks', 'singleVariant', 'slowLink', 'stallCap']) {
    assert.doesNotMatch(player, new RegExp(`\\b${name}\\(`), `player.js calls no ${name}() of its own`);
  }
  // The paused takeover: a user-state change asks the model; 'release' lets the session go, 'refresh-card' follows the other device.
  assert.match(player, /userState\.subscribe\(\(ids\) => this\.#onUserState\(ids\)\);/);
  const onUserState = body('#onUserState(ids) {');
  assert.match(onUserState, /const action = userStateAction\(\{/);
  assert.match(onUserState, /if \(action === 'refresh-card'\) this\.#refreshStoppedCard\(\); else if \(action === 'release'\) this\.#release\('takeover'\);/);
  const release = body('#release(reason) {');
  assert.match(release, /const plan = releasePlan\(\{/);
  assert.match(release, /if \(!plan\) return false;/);
  assert.match(release, /void reporter\.end\(plan\.endPosition\);/, 'the DELETE takes the plan\'s position (none)');
  assert.match(release, /this\.#released = plan\.released;/);
  // The stopped card from what the other device stored; Play on a released session; the offer card.
  assert.match(body('#stoppedCard(reason, position) {'), /stoppedCard\(\{ reason, position, stored: userState\.get\(this\.s\.session\?\.itemId\), \.\.\.this\.#deviceInputs\(\), hasNext: /);
  assert.match(body('#choice(local, stored) {'), /return deviceChoice\(\{ local, stored: stored \?\? null, \.\.\.this\.#deviceInputs\(\) \}\);/);
  assert.match(body('async #resumeReleased() {'), /if \(releasedPlay\(choice\) === 'resume'\) \{ this\.#recreate\('resume', \{ position: released\.position \}\);/);
  assert.match(body('async #resumeReleased() {'), /this\.#offerChoice\(choice\);/);
  assert.match(body('#offerChoice(choice) {'), /s\.message = this\.#cardActions\(offerCard\(\{ choice, hasNext: /);
  // The slow-link cap: 'waiting' starts a wait the model excuses or not; the second tick asks the model and sends its cap.
  assert.match(player, /on\('waiting', \(\) => \{ this\.#setBuffering\(true\); this\.#stallWait\(\);/);
  assert.match(player, /this\.#ensurePlaying\(\); this\.#stallTick\(\); \}, RESUME_WATCH_MS\);/);
  assert.match(body('#stallWait() {'), /const excused = stallExcused\(\{.*this\.#stall\.waitStart\(\{ excused \}\);/);
  const tick = body('#stallTick() {');
  assert.match(tick, /const step = stallStep\(\{/);
  assert.match(tick, /asked: this\.#stallAsked/);
  assert.match(tick, /disarmed: this\.#stallDisarmed/);
  assert.match(tick, /stalled: \(\) => this\.#stall\.stalled\(\)/);
  assert.match(tick, /if \(step\.cap !== null\) \{ this\.#stallAskTally = this\.#stall\.tally\(\); this\.#applyStallCap\(step\.cap\); \}/);
  assert.match(body('async #applyStallCap(cap) {'), /this\.#stallAsked = true;/, 'once per title');
  // The carried choice goes into the next title's create.
  assert.match(body('playNext({ auto = false } = {}) {'), /const detail = carrying\(this\.#carry\) \? this\.#nextDetail\(next\.id\) : null;/);
  assert.match(body('#startTitle(request, item, released = null, { detail = null, playingLanguage = null } = {}) {'), /const carried = detail \? this\.#carried\(request, read, playingLanguage\) : request; this\.#request = carried; this\.#create\(carried, gen\);/);
  assert.match(body('#carried(request, detail, playingLanguage) {'), /const created = carriedCreate\(\{ request, carry: this\.#carry, detail, playingLanguage, readLanguage: this\.#readLanguage\(\), autoForced: this\.#autoForced\(\) \}\);.*return created\.request;/);
});

test('Home freezes the whole stage — picture and "Previously" strip — while hidden, blurred or under the player, and the thaw swaps both without a fade', () => {
  // A tripwire on the text (whitespace-folded); the strip under the player is checked live (tests/ui/live.test.mjs, Home behind the player).
  const home = read(at('renderer', 'js', 'views', 'home.js'));
  const flat = (text) => text.replace(/\s+/g, ' ');
  const member = (header) => {
    const start = home.indexOf(`\n  ${header}`);
    assert.ok(start >= 0, `home.js has ${header}`);
    return flat(home.slice(start, home.indexOf('\n  }\n', start)));
  };
  const body = member('function showFilmstrip(current, { instant = false } = {}) {');
  const frozen = body.indexOf('if (clock.frozen) { current.filmstripStale = true; return true; }');
  assert.ok(frozen >= 0, 'a frozen stage marks the strip stale and returns');
  assert.ok(frozen < body.indexOf('filmstrip.show('), 'before any rebuild (no sheet fetch, decode or swap while frozen)');
  assert.match(body, /filmstrip\.show\(\{ key, \.\.\.strip, onPick: .*\}, \{ isCurrent: isCurrentGen\(current\.gen\), instant \}\);/);
  // Frozen = hidden, blurred or the player open: the three reasons feed the one clock.
  assert.match(flat(home), /ctx\.listen\(window, 'blur', \(\) => freeze\('blur', true\)\);/);
  assert.match(flat(home), /freeze\('player', open\);/);
  // Every caller goes through showFilmstrip (no direct show elsewhere), and the thaw swaps picture and strip at once.
  assert.equal(home.split('filmstrip.show(').length - 1, 1, 'one place shows the strip');
  assert.match(flat(home), /if \(!on && !clock\.frozen && subject\?\.pictureStale\) refreshPicture\(subject, \{ stale: true, instant: true \}\);/);
  assert.match(flat(home), /if \(!on && !clock\.frozen && subject\?\.filmstripStale && stageRoot\.dataset\.stageState === 'settle'\) showFilmstrip\(subject, \{ instant: true \}\);/);
  assert.match(member('function refreshPicture(current, { stale = false, instant = false } = {}) {'), /if \(clock\.frozen\) \{ current\.pictureStale = true; return; \}.*stage\.show\(\{ \.\.\.picture, .*instant \}\);/);
});

// Four hygiene FENCES: static checks over the source text, as the tests above. Each names its own exception, if any.
const RENDERER_SOURCES = RENDERER.map((file) => [rel(file), read(file)]);
// Comments are not calls: a `//` line comment and `/* … */` blocks are blanked before matching.
const code = (text) => text.replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|[^:'"`])\/\/.*$/gm, '$1');

test('fence (1): only core/session.js calls shell.activate / ask / settleAsk / leaveSwitch / reauthenticate (one exception)', () => {
  // EXCEPTION: main.js renewAccess's line `const answer = shell.reauthenticate()…`, kept byte-identical on purpose; it is
  // run through the registry (`session.run(own, () => answer)`). Moving or removing it is the owner's call, not a hygiene edit.
  const allowed = new Set(['renderer/js/main.js:shell.reauthenticate']);
  const callers = [];
  for (const [name, text] of RENDERER_SOURCES) {
    if (name === 'renderer/js/core/session.js') continue;
    for (const m of code(text).matchAll(/\bshell\.(activate|ask|settleAsk|leaveSwitch|reauthenticate)\s*\(/g)) callers.push(`${name}:shell.${m[1]}`);
  }
  assert.deepEqual(callers.filter((x) => !allowed.has(x)), [], 'only session.js calls the activation methods');
  assert.ok(callers.filter((x) => allowed.has(x)).length <= 1, 'the exception is ONE call');
});

test('fence (2): only core/auth-pad.js imports components/pin-pad.js (one exception: views/profiles.js)', () => {
  const importers = [];
  for (const [name, text] of RENDERER_SOURCES) {
    for (const m of code(text).matchAll(SPECIFIER)) {
      const spec = m[1] ?? m[2] ?? m[3];
      if (spec && /(^|\/)pin-pad\.js$/.test(spec)) importers.push(name);
    }
  }
  // EXCEPTION: views/profiles.js keeps its pin-pad import for unlockPick's two pads, until unlock / relock go.
  assert.deepEqual([...new Set(importers)].sort(), ['renderer/js/core/auth-pad.js', 'renderer/js/views/profiles.js']);
});

test('fence (3): access.hold( is called only in main.js, at its three sites (inUseWord, renewAccess, handleAuthRequired)', () => {
  const sites = [];
  for (const [name, text] of RENDERER_SOURCES) {
    const n = code(text).split(/\baccess\.hold\(/).length - 1;
    if (n) sites.push([name, n]);
  }
  assert.deepEqual(sites, [['renderer/js/main.js', 3]]);
});

test('fence (4): main.js\'s two background /welcome navigations each read the ONE predicate first', () => {
  const main = code(read(at('renderer', 'js', 'main.js')));
  const navigations = [...main.matchAll(/router\.navigate\('\/welcome'/g)].map((m) => m.index);
  assert.equal(navigations.length, 2, 'two /welcome navigations');
  for (const at of navigations) {
    const fn = main.lastIndexOf('function ', at);
    const before = main.slice(fn, at);
    assert.match(before, /if \(!backgroundRouteAllowed\(/, `the navigation at offset ${at} is guarded by backgroundRouteAllowed in its own function`);
  }
});
