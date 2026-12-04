// Home stage geometry: every position and size on the stage Home, in CSS px, from the
// window size. DOM-free (tests/renderer/home-geometry.test.mjs).
//
//   const g = homeGeometry({ width: innerWidth, height: innerHeight, tv, dockH });
//   g.title.y, g.rail.y, g.tiles.posters.pitch, g.density.posters …
//
// Rules:
//   - Two desktop reference tables (1280×800, 1920×1080) and one TV table (1920×1080).
//   - 1280 ≤ W ≤ 1920 (desktop): every value interpolates linearly by W; above 1920 (and TV at 4K) the 1920
//     table scales by s = min(W/1920, H/1080), so the composition is identical at 1920×1080@2,
//     2560×1440@1.5 and 3840×2160@1 — only the pixel count changes. TV below 1920 scales by W/1920.
//   - Boxes are rounded to even CSS px (DPR 1.5 lands on whole device pixels); type sizes to whole px.
//     Home never uses rem (the root steps 16/17/19/24 px would make it fractional).
//   - The rail is anchored to the bottom of the window (a taller window gives the stage more picture, never a
//     different rail); the panel sits a fixed gap above it. The music dock pushes both up. Short windows keep the
//     premise (as the TV's stage does) and the buttons longest: they drop the people line, shrink the title's box, drop
//     the premise's second line, shrink the title more, then the buttons, and only then the premise and the progress.

const DESKTOP_SMALL = {
  ref: [1280, 800],
  gutter: 64,
  topbar: 60,
  panelW: 540,
  title: { w: 380, h: 96, y: 92, fs: [44, 36, 30] },
  facts: { y: 198, fs: 15, lh: 20 },
  reason: { y: 222, fs: 15, lh: 20 },
  progress: { y: 246, w: 280 },
  overview: { y: 256, fs: 15, lh: 21 },
  people: { y: 304, fs: 14, lh: 20 },
  actions: { y: 336, h: 40 },
  rail: { y: 444, fs: 18, slot: 32 },
  poster: { w: 150, h: 225, pitch: 162 },
  landscape: { w: 264, h: 149, pitch: 276 },
  square: { w: 225, h: 225, pitch: 237 },
  rowGap: 24,
  travel: 15,
  hint: 13,
  plate: { w: 300, h: 450 },
  cover: 360,
  timeline: 320,
  filmstrip: { w: 120, gap: 8, fs: 13, lh: 18 },
};

const DESKTOP = {
  ref: [1920, 1080],
  gutter: 96,
  topbar: 72,
  panelW: 720,
  title: { w: 560, h: 160, y: 168, fs: [64, 52, 44] },
  facts: { y: 344, fs: 18, lh: 26 },
  reason: { y: 378, fs: 18, lh: 26 },
  progress: { y: 410, w: 320 },
  overview: { y: 422, fs: 19, lh: 28 },
  people: { y: 488, fs: 16, lh: 22 },
  actions: { y: 532, h: 48 },
  rail: { y: 664, fs: 22, slot: 40 },
  poster: { w: 192, h: 288, pitch: 208 },
  landscape: { w: 336, h: 189, pitch: 352 },
  square: { w: 288, h: 288, pitch: 304 },
  rowGap: 24,
  travel: 17,
  hint: 15,
  plate: { w: 380, h: 570 },
  cover: 520,
  timeline: 480,
  filmstrip: { w: 160, gap: 10, fs: 14, lh: 20 },
};

const TV = {
  ref: [1920, 1080],
  gutter: 120,
  topbar: 96,
  panelW: 880,
  title: { w: 640, h: 180, y: 120, fs: [76, 64, 52] },
  facts: { y: 316, fs: 26, lh: 34 },
  reason: { y: 356, fs: 26, lh: 34 },
  progress: { y: 398, w: 400 },
  overview: { y: 410, fs: 26, lh: 38 },
  people: { y: 494, fs: 24, lh: 32 },
  actions: { y: 540, h: 56 },
  rail: { y: 624, fs: 30, slot: 48 },
  poster: { w: 232, h: 348, pitch: 256 },
  landscape: { w: 400, h: 225, pitch: 424 },
  square: { w: 348, h: 348, pitch: 372 },
  rowGap: 24,
  travel: 24,
  hint: 22,
  plate: { w: 420, h: 630 },
  cover: 560,
  timeline: 600,
  filmstrip: { w: 192, gap: 12, fs: 20, lh: 26 },
};

const TOP_CLEARANCE = 24; // the panel never comes closer than this to the top bar
const PANEL_GAP = 36; // px at 1920: the panel's last line (the buttons) sits this far above the rows' heading, as on the TV
const FILMSTRIP_FRAMES = 5;
const FILMSTRIP_MIN_W = 96; // narrower frames read as noise: no filmstrip then
const PERCENT_VISIBLE = 0.8; // a title counts as visible when ≥ 80 % of it is on screen

/** Nearest even number (whole device px at DPR 1, 1.5 and 2). */
export const even = (value) => 2 * Math.round(value / 2);
const whole = (value) => Math.round(value);
const lerp = (a, b, t) => a + (b - a) * t;

/** Every numeric leaf of two same-shaped tables mixed: f(a, b) (arrays element-wise). */
function mix(a, b, f) {
  if (typeof a === 'number') return f(a, b);
  if (Array.isArray(a)) return a.map((value, index) => mix(value, b[index], f));
  return Object.fromEntries(Object.keys(a).map((key) => [key, mix(a[key], b[key], f)]));
}

const scaled = (table, s) => mix(table, table, (value) => value * s);

/** The reference table for a window, before vertical anchoring: { table, scale, refHeight }. */
function baseTable({ width, height, tv }) {
  if (tv) {
    const s = width >= 1920 ? Math.min(width / 1920, height / 1080) : width / 1920;
    return { table: scaled(TV, s), scale: s, refHeight: 1080 * s };
  }
  if (width > 1920) {
    const s = Math.min(width / 1920, height / 1080);
    return { table: scaled(DESKTOP, s), scale: s, refHeight: 1080 * s };
  }
  if (width < 1280) {
    const s = Math.min(width / 1280, height / 800);
    return { table: scaled(DESKTOP_SMALL, s), scale: s * (1280 / 1920), refHeight: 800 * s };
  }
  const t = (width - 1280) / 640;
  return { table: mix(DESKTOP_SMALL, DESKTOP, (a, b) => lerp(a, b, t)), scale: lerp(1280, 1920, t) / 1920, refHeight: lerp(800, 1080, t) };
}

/** Titles at least 80 % on screen when a row of tiles (width w, pitch p) starts at the gutter. */
export function visibleTitles({ width, gutter, w, pitch }) {
  let count = 0;
  for (let i = 0; i < 200; i += 1) {
    const left = gutter + i * pitch;
    if (left >= width) break;
    if (Math.min(w, width - left) / w >= PERCENT_VISIBLE) count += 1;
  }
  return count;
}

/** Display-type title size for a title of `length` characters: the table's three buckets. */
export function titleSize(length, sizes) {
  if (length <= 14) return sizes[0];
  if (length <= 24) return sizes[1];
  return sizes[2];
}

/**
 * The stage geometry for a window of `width`×`height` CSS px (`tv`: TV mode; `dockH`: music dock height).
 * All boxes are even CSS px; `shown` flags tell the panel which optional slots fit.
 */
export function homeGeometry({ width, height, tv = false, dockH = 0 } = {}) {
  const W = Math.max(320, Number(width) || 1920);
  const H = Math.max(240, Number(height) || 1080);
  const { table: t, scale, refHeight } = baseTable({ width: W, height: H, tv });

  // Rail anchored to the bottom: a taller window moves the rail and the panel down, a shorter one up;
  // the music dock lifts both.
  const dy = H - refHeight - Math.max(0, Number(dockH) || 0);
  const gutter = even(t.gutter);
  const topbar = even(t.topbar);

  // Panel slots, top to bottom, at the reference positions plus dy — the whole panel lowered to sit a short gap above the
  // rows (PANEL_GAP), as the TV's stage does: no empty band between the words and the rows, and the room above it keeps
  // the premise its two lines in a short window.
  const drop = Math.max(0, t.rail.y - (t.actions.y + t.actions.h) - PANEL_GAP * scale);
  let titleY = t.title.y + dy + drop;
  let factsY = t.facts.y + dy + drop;
  let reasonY = t.reason.y + dy + drop;
  let progressY = t.progress.y + dy + drop;
  let overviewY = t.overview.y + dy + drop;
  const peopleY = t.people.y + dy + drop;
  const actionsY = t.actions.y + dy + drop;
  let lines = 2;
  let people = true;
  let buttons = true; // the actions row
  let lower = true; // the overview and the progress (with people and actions)
  const limit = topbar + TOP_CLEARANCE;
  const lift = (amount) => {
    titleY += amount;
    factsY += amount;
    reasonY += amount;
    progressY += amount;
    overviewY += amount;
  };
  // The title box gives way at its top — its bottom, and so everything under it, stays — down to `floor` of its height;
  // a logo is contained in what is left and the title's type steps down with it.
  let titleH = t.title.h;
  let titleFs = t.title.fs;
  const shrinkTitle = (floor) => {
    if (titleY >= limit) return;
    const kept = Math.max(t.title.h * floor, titleH - (limit - titleY));
    titleY += titleH - kept;
    titleH = kept;
    titleFs = t.title.fs.map((size) => size * (kept / t.title.h));
  };
  // A short window (or the music dock up) keeps the title's premise (as the TV's stage does) and its buttons (the
  // mouse's way to play) the longest. It gives up, in order: the people line, a third of the title's height, the premise's
  // second line, more of the title's height, the action buttons (the premise takes their place), and only then the
  // premise and the progress.
  if (titleY < limit) {
    people = false;
    lift(actionsY - peopleY);
  }
  shrinkTitle(0.65);
  if (titleY < limit) {
    lines = 1;
    lift(t.overview.lh);
  }
  shrinkTitle(0.4);
  if (titleY < limit) {
    buttons = false;
    lift(actionsY + t.actions.h - (overviewY + lines * t.overview.lh));
  }
  if (titleY < limit) {
    lower = false;
    lift(actionsY + t.actions.h - (progressY + 4));
  }
  // The title never runs into the top bar.
  shrinkTitle(0.3);

  const railY = t.rail.y + dy;
  const tile = (spec) => {
    const w = even(spec.w);
    const h = even(spec.h);
    return { w, h, pitch: even(spec.pitch), top: even(railY + t.rail.slot) };
  };
  const tiles = { posters: tile(t.poster), landscape: tile(t.landscape), squares: tile(t.square) };
  const rowGap = even(t.rowGap);
  const slot = even(t.rail.slot);
  const peek = Object.fromEntries(Object.entries(tiles).map(([kind, spec]) => [kind, even(railY) + slot + spec.h + rowGap]));
  const density = Object.fromEntries(Object.entries(tiles).map(([kind, spec]) => [kind, visibleTitles({ width: W, gutter, w: spec.w, pitch: spec.pitch })]));

  // Stage art: 2 % wider than the window (drift and settle room), never cover-cropped.
  const art = { w: even(W * 1.02), spare: even(W * 0.02) };
  const stageBottom = even(railY) - 8; // the stage ends just above the rail heading
  const plateH = Math.min(t.plate.h, stageBottom - topbar - 16);
  const plate = { h: even(plateH), w: even(plateH * (t.plate.w / t.plate.h)), y: even(Math.max(topbar + 8, stageBottom - plateH)) };
  const cover = even(Math.min(t.cover, stageBottom - topbar - 16));
  // "Previously" (the Continue pick-up stage): five frames right-aligned at the gutter, ending just above the
  // rail heading, never over the panel's text column; narrower windows get narrower frames, then none.
  const stripGap = even(t.filmstrip.gap);
  const stripRoom = W - gutter - (gutter + even(t.panelW) + 2 * stripGap * 2);
  const frameW = even(Math.min(t.filmstrip.w, (stripRoom - (FILMSTRIP_FRAMES - 1) * stripGap) / FILMSTRIP_FRAMES));
  const filmstrip = {
    shown: frameW >= FILMSTRIP_MIN_W,
    count: FILMSTRIP_FRAMES,
    w: frameW,
    gap: stripGap,
    right: gutter,
    bottom: even(H - stageBottom + 8),
    fs: whole(t.filmstrip.fs),
    lh: even(t.filmstrip.lh),
  };

  return {
    width: W,
    height: H,
    tv: Boolean(tv),
    scale,
    gutter,
    topbar,
    panel: { x: gutter, w: even(t.panelW), top: even(titleY) },
    title: { x: gutter, y: even(titleY), w: even(t.title.w), h: even(titleH), fs: titleFs.map(whole) },
    facts: { y: even(factsY), fs: whole(t.facts.fs), lh: even(t.facts.lh) },
    reason: { y: even(reasonY), fs: whole(t.reason.fs), lh: even(t.reason.lh) },
    progress: { y: even(progressY), w: even(t.progress.w), shown: lower },
    // A row where no title has a reason or progress closes their slots: the title and facts sit this much lower,
    // right above the premise (decided per row, so nothing moves between the titles of one row).
    collapse: lower ? even(overviewY) - even(reasonY) : 0,
    overview: { y: even(overviewY), fs: whole(t.overview.fs), lh: even(t.overview.lh), lines: lower ? lines : 0 },
    people: { y: even(peopleY), fs: whole(t.people.fs), lh: even(t.people.lh), shown: lower && people },
    actions: { y: even(actionsY), h: even(t.actions.h), icon: even(t.actions.h * 0.42), shown: lower && buttons },
    // The rail is masked above maskTop: never above the action row (TV reveals it on Up), so a folding row is
    // never drawn under the panel.
    rail: { y: even(railY), fs: whole(t.rail.fs), slot, rowGap, maskTop: even(Math.max(railY - 40 * scale, actionsY + t.actions.h + 4 * scale)) },
    tiles,
    peek,
    density,
    travel: { fs: whole(t.travel), gap: even(8 * Math.max(scale, 0.75)) },
    hint: { fs: whole(t.hint) },
    art,
    plate,
    cover,
    timeline: even(t.timeline),
    filmstrip,
    stageBottom,
  };
}
