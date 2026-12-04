// CSS lint: no selector may name a UA-shadow pseudo-element (::placeholder, ::-webkit-*, …) AND
// test an attribute the focus engine or the app flips at run time (data-current, data-has-current, data-recede, any
// html[data-*] / :root[data-*]). Blink then turns that attribute's invalidation set into "invalidates subtree": every
// grid exit / entry restyled the whole 3,200-title grid (6,572 elements) inside the key. Set a custom property on the
// host instead and read it in the pseudo-element (search.css, components.css).
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync, statSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const CSS_ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../renderer/css');
const SHADOW_PSEUDO = /::(?:placeholder|-webkit-[\w-]+|-internal-[\w-]+|file-selector-button|cue|part\(|slotted\(|details-content|picker|backdrop)/;
const RUNTIME_ATTRIBUTE = /\[data-(?:current|has-current|recede)\b|(?:^|[\s>+~(,])(?:html|:root)\[data-/;

// One element each, changed rarely: player.css's volume slider (data-current on the slider itself; html[data-input] and
// html[data-motion] change with the input modality / the motion setting, not per key). Keyed by file and selector.
const ALLOWED = new Map([
  ['player.css', new Set([
    '.player-volume-slider[data-current]::-webkit-slider-runnable-track',
    '.player-volume-slider[data-current]::-webkit-slider-thumb',
    'html[data-input="pointer"] .player-volume-slider:hover::-webkit-slider-thumb',
    'html[data-motion="reduced"] .player-volume-slider::-webkit-slider-thumb',
  ])],
]);

function cssFiles(dir) {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name);
    return statSync(full).isDirectory() ? cssFiles(full) : name.endsWith('.css') ? [full] : [];
  });
}

/** Every selector in a stylesheet (comments removed; at-rule preludes skipped; nested blocks walked). */
export function selectorsOf(text) {
  const clean = text.replace(/\/\*[\s\S]*?\*\//g, '');
  const selectors = [];
  const prelude = /([^{}]+)\{/g;
  for (let match = prelude.exec(clean); match; match = prelude.exec(clean)) {
    const head = match[1].trim();
    if (!head || head.startsWith('@')) continue;
    let depth = 0;
    let start = 0;
    for (let i = 0; i <= head.length; i++) {
      const c = head[i];
      if (c === '(' || c === '[') depth++;
      else if (c === ')' || c === ']') depth--;
      else if ((c === ',' && depth === 0) || i === head.length) {
        const selector = head.slice(start, i).trim().replace(/\s+/g, ' ');
        if (selector) selectors.push(selector);
        start = i + 1;
      }
    }
  }
  return selectors;
}

export function offending(selector) {
  return SHADOW_PSEUDO.test(selector) && RUNTIME_ATTRIBUTE.test(selector);
}

test('no UA-shadow pseudo-element in a selector keyed on a focus or html[data-*] attribute', () => {
  const found = [];
  for (const file of cssFiles(CSS_ROOT)) {
    const name = path.relative(CSS_ROOT, file);
    for (const selector of selectorsOf(readFileSync(file, 'utf8'))) {
      if (offending(selector) && !ALLOWED.get(name)?.has(selector)) found.push(`${name}: ${selector}`);
    }
  }
  assert.deepEqual(found, []);
});

// Zone-level focus attributes. data-has-current and data-recede move between whole zones (a 3,200-title grid,
// a row) on every zone change. A selector that tests one of them and then goes on to a descendant (`X[data-has-current]
// .icon`) makes Blink restyle every element of that descendant class under the zone that changed: every card's icons and
// art when the highlight enters or leaves a grid. Set a custom property on the host instead (components.css .input-with-icon,
// search.css). The existing ones are listed here on purpose: each reaches a class that a zone holds a few of, except the
// recede rule — the known residual of the grid key cost (≈ 6 ms at 360 loaded cards; scoping it to on-screen cards is open).
const ZONE_ATTRIBUTE_THEN_DESCENDANT = /\[data-(?:has-current|recede)\b[^\]]*\][^\s>+~,]*\s*[>+~\s]\s*[^\s]/;
const ZONE_ALLOWED = new Map([
  ['components.css', new Set([
    'html:not([data-input="pointer"]) [data-has-current] .btn-primary:not([data-current])', // Home stage actions only (one zone; keys, not the mouse)
    'html:not([data-input="pointer"]) [data-has-current] .btn-primary:not([data-current])::after',
    '[data-recede] .card-link:not([data-current]) .card-art', // the residual (see above)
  ])],
  ['music.css', new Set([
    '.track-row[data-has-current] .track-main::before', // a track row's own parts
    '.track-row[data-has-current] + .track-row .track-main::before',
    'html[data-input="pointer"] .track-row[data-has-current] .track-more',
  ])],
  ['player.css', new Set(['.player-volume[data-has-current] .player-volume-slider'])],
  ['views/search.css', new Set([
    '.search-box[data-has-current] .search-input', // the field's own parts
    '.search-box[data-has-current] .search-clear:not([data-current])',
    '.search-box[data-has-current] .search-esc',
  ])],
]);

export function zoneKeyed(selector) {
  return ZONE_ATTRIBUTE_THEN_DESCENDANT.test(selector);
}

test('a zone-level focus attribute (data-has-current, data-recede) keys a descendant only where allow-listed', () => {
  const found = [];
  for (const file of cssFiles(CSS_ROOT)) {
    const name = path.relative(CSS_ROOT, file);
    for (const selector of selectorsOf(readFileSync(file, 'utf8'))) {
      if (zoneKeyed(selector) && !ZONE_ALLOWED.get(name)?.has(selector)) found.push(`${name}: ${selector}`);
    }
  }
  assert.deepEqual(found, []);
  assert.equal(zoneKeyed('.input-with-icon[data-has-current] > .icon'), true);
  assert.equal(zoneKeyed('[data-recede] .card-link .card-art'), true);
  assert.equal(zoneKeyed('.a[data-has-current] + .b'), true);
  assert.equal(zoneKeyed('.input-with-icon[data-has-current]'), false, 'the host itself (a custom property) is fine');
  assert.equal(zoneKeyed('.grid-cell:hover, .grid-cell[data-has-current]'), false);
  assert.equal(zoneKeyed('.card-link[data-current] .card-art'), false, 'data-current is per item, not per zone');
  for (const [file, set] of ZONE_ALLOWED) {
    const present = new Set(selectorsOf(readFileSync(path.join(CSS_ROOT, file), 'utf8')));
    for (const selector of set) assert.ok(present.has(selector), `${file}: allow-listed selector gone: ${selector}`);
  }
});

test('the lint sees the shapes it is for (and not the safe ones)', () => {
  assert.equal(offending('.search-box[data-has-current] .search-input::placeholder'), true);
  assert.equal(offending('.input[data-current]::placeholder'), true);
  assert.equal(offending('html[data-tv] .x::-webkit-scrollbar'), true);
  assert.equal(offending(':root[data-motion="reduced"] input::-webkit-slider-thumb'), true);
  assert.equal(offending('[data-recede] .card::placeholder'), true);
  assert.equal(offending('.search-input::placeholder'), false, 'no runtime attribute');
  assert.equal(offending('.card-link[data-current]::before'), false, '::before is no UA shadow part');
  assert.equal(offending('.x[data-current-source="key"] .y'), false, 'no pseudo-element');
  assert.deepEqual(selectorsOf('/* a, b */ .a, .b[x="1,2"] { c: d } @media (x) { .e:is(.f, .g) { h: i } }'), ['.a', '.b[x="1,2"]', '.e:is(.f, .g)']);
  // Every allowed selector still exists (a stale allow-list entry is an error too).
  for (const [file, set] of ALLOWED) {
    const present = new Set(selectorsOf(readFileSync(path.join(CSS_ROOT, file), 'utf8')));
    for (const selector of set) assert.ok(present.has(selector), `${file}: allow-listed selector gone: ${selector}`);
  }
});

// ---- Forced colours (Windows High Contrast) -----------------------------------------------------------------------------
// Forced colours erase backgrounds and shadows. A control whose state is drawn only by them needs a system-colour marker
// in a `@media (forced-colors: active)` block, and that block must come after the control's own rules (an equal-specificity
// rule later in the cascade would win over it: the switch knob's #fff did, in a first draft of these rules).

/** Rules of a stylesheet, in order: { selectors, decls: Map(prop → value), forced (inside forced-colors), at (offset) }. */
export function rulesOf(text) {
  const clean = text.replace(/\/\*[\s\S]*?\*\//g, '');
  const rules = [];
  const walk = (from, to, forced) => {
    let i = from;
    while (i < to) {
      const open = clean.indexOf('{', i);
      if (open === -1 || open >= to) return;
      const head = clean.slice(i, open).trim();
      let depth = 1;
      let j = open + 1;
      while (j < to && depth) {
        if (clean[j] === '{') depth++;
        else if (clean[j] === '}') depth--;
        j++;
      }
      if (head.startsWith('@')) walk(open + 1, j - 1, forced || /^@media[^{]*forced-colors:\s*active/.test(head));
      else {
        const decls = new Map();
        for (const part of clean.slice(open + 1, j - 1).split(';')) {
          const colon = part.indexOf(':');
          if (colon > 0) decls.set(part.slice(0, colon).trim(), part.slice(colon + 1).trim());
        }
        rules.push({ selectors: selectorsOf(`${head} {}`), decls, forced, at: open });
      }
      i = j;
    }
  };
  walk(0, clean.length, false);
  return rules;
}

/** The stylesheets in cascade order: index.html's <link>s (renderer/css/…), then any other file. */
function cascadeFiles() {
  const index = readFileSync(path.join(CSS_ROOT, '..', 'index.html'), 'utf8');
  const linked = [...index.matchAll(/<link rel="stylesheet" href="css\/([^"]+)"/g)].map((match) => path.join(CSS_ROOT, match[1]));
  return [...linked, ...cssFiles(CSS_ROOT).filter((file) => !linked.includes(file))];
}

/**
 * Every forced-colours declaration for `selector`, and whether each such rule comes after all of the selector's own
 * (non-forced) rules in the cascade — across files, in index.html's order.
 */
function forcedFor(selector) {
  const all = cascadeFiles().flatMap((file, order) => rulesOf(readFileSync(file, 'utf8')).map((rule) => ({ ...rule, order, file: path.relative(CSS_ROOT, file) })));
  const later = (a, b) => a.order > b.order || (a.order === b.order && a.at > b.at);
  const own = all.filter((rule) => !rule.forced && rule.selectors.includes(selector));
  const found = all.filter((rule) => rule.forced && rule.selectors.includes(selector)).map((rule) => ({ ...rule, afterOwn: own.every((other) => later(rule, other)) }));
  const decls = new Map(found.flatMap((rule) => [...rule.decls]));
  return { decls, ok: found.length > 0 && found.every((rule) => rule.afterOwn), found };
}

test('forced colours: a switch shows its state with system colours, after its own rules', () => {
  const track = forcedFor('.switch');
  assert.ok(track.ok, '.switch has a forced-colours rule after its own rules');
  assert.match(track.decls.get('border') ?? '', /ButtonText/, 'off: a ButtonText ring');
  const knob = forcedFor('.switch::after');
  assert.ok(knob.ok, '.switch::after has a forced-colours rule after its own rules');
  assert.equal(knob.decls.get('forced-color-adjust'), 'none');
  assert.match(knob.decls.get('background') ?? '', /ButtonText/, 'off: a ButtonText knob');
  for (const on of ['.switch[aria-checked="true"]', '.switch[data-current][aria-checked="true"]']) {
    const rule = forcedFor(on);
    assert.ok(rule.ok, `${on} has a forced-colours rule after its own rules`);
    assert.equal(rule.decls.get('forced-color-adjust'), 'none', on);
    assert.match(rule.decls.get('background') ?? '', /Highlight/, `${on}: a Highlight track`);
  }
  const onKnob = forcedFor('.switch[aria-checked="true"]::after');
  assert.ok(onKnob.ok);
  assert.match(onKnob.decls.get('background') ?? '', /HighlightText/, 'on: a HighlightText knob');
});

test('forced colours: selected-but-not-current controls keep a marker', () => {
  assert.match(forcedFor('.segmented button[aria-checked="true"]').decls.get('border') ?? '', /ButtonText/, 'the chosen segment: a border');
  for (const selected of ['.topbar-link[aria-current="page"]', '.settings-nav-item[aria-current]', '.season-tab[aria-selected="true"]', '[role="tab"][aria-selected="true"]']) {
    assert.match(forcedFor(selected).decls.get('text-decoration') ?? '', /underline/, `${selected}: underlined`);
  }
  assert.match(forcedFor('[data-current]').decls.get('outline') ?? '', /Highlight/, 'the current item: a Highlight outline');
});

test('rulesOf: rules in order, nested at-rules walked, forced-colours blocks marked', () => {
  const rules = rulesOf('.a { b: c; d: e } @media (forced-colors: active) { .a, .f { b: g } } @media (x) { .h { i: j } }');
  assert.deepEqual(rules.map((rule) => [rule.selectors, rule.forced]), [[['.a'], false], [['.a', '.f'], true], [['.h'], false]]);
  assert.equal(rules[0].decls.get('d'), 'e');
});
