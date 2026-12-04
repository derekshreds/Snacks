// views/home-geometry.js: the stage Home's tables, interpolation, 4K scaling, even px, dock and short windows.
import test from 'node:test';
import assert from 'node:assert/strict';
import { homeGeometry, visibleTitles, titleSize, even } from '../../renderer/js/views/home-geometry.js';

/** Every number in the geometry that is a box (not a type size, scale or count) is even. */
function boxesEven(g) {
  const boxes = [g.gutter, g.topbar, g.panel.x, g.panel.w, g.title.y, g.title.w, g.title.h, g.facts.y, g.reason.y, g.progress.y,
    g.progress.w, g.overview.y, g.people.y, g.actions.y, g.actions.h, g.rail.y, g.rail.slot, g.rail.rowGap, g.art.w, g.plate.w, g.plate.h,
    ...Object.values(g.tiles).flatMap((t) => [t.w, t.h, t.pitch, t.top]), ...Object.values(g.peek)];
  for (const value of boxes) assert.equal(value % 2, 0, `${value} is not even`);
}

test('desktop 1920×1080 is the reference table', () => {
  const g = homeGeometry({ width: 1920, height: 1080 });
  assert.equal(g.gutter, 96);
  // The table's panel, lowered to sit 36 px (PANEL_GAP) above the rows' heading, as on the TV.
  assert.deepEqual([g.title.y, g.title.w, g.title.h], [216, 560, 160]);
  assert.equal(g.facts.y, 392);
  assert.equal(g.reason.y, 426);
  assert.equal(g.progress.y, 458);
  assert.equal(g.overview.y, 470);
  assert.equal(g.overview.lines, 2);
  assert.equal(g.people.y, 536);
  assert.equal(g.actions.y, 580);
  assert.equal(g.rail.y, 664);
  assert.equal(g.rail.y - (g.actions.y + g.actions.h), 36, 'no empty band between the buttons and the rows');
  assert.deepEqual(g.tiles.posters, { w: 192, h: 288, pitch: 208, top: 704 });
  assert.deepEqual(g.tiles.landscape, { w: 336, h: 190, pitch: 352, top: 704 }, 'landscape 189 rounds to even');
  assert.equal(g.peek.posters, 1016, 'next row heading + 32 px of art under a poster row');
  assert.equal(g.peek.landscape, 918);
  boxesEven(g);
});

test('desktop 1280×800 is the small reference table', () => {
  const g = homeGeometry({ width: 1280, height: 800 });
  assert.equal(g.gutter, 64);
  assert.deepEqual([g.title.y, g.title.w, g.title.h], [136, 380, 96]);
  assert.equal(g.facts.y, 242);
  assert.equal(g.actions.y, 380);
  assert.equal(g.rail.y, 444);
  assert.equal(g.rail.y - (g.actions.y + g.actions.h), 24, 'the gap scales with the window (36 px at 1920)');
  assert.equal(g.tiles.posters.top, 476);
  assert.equal(g.tiles.posters.pitch, 162);
  boxesEven(g);
});

test('TV 1920×1080: 120 px safe gutters, every panel line ≥ 24 px', () => {
  const g = homeGeometry({ width: 1920, height: 1080, tv: true });
  assert.equal(g.gutter, 120);
  assert.equal(g.title.y, 120);
  assert.equal(g.rail.y, 624);
  assert.deepEqual(g.tiles.posters, { w: 232, h: 348, pitch: 256, top: 672 });
  for (const size of [g.facts.fs, g.reason.fs, g.overview.fs, g.people.fs, g.travel.fs]) assert.ok(size >= 24, `${size} < 24`);
  boxesEven(g);
});

test('between 1280 and 1920 every value interpolates by width', () => {
  const g = homeGeometry({ width: 1600, height: 940 });
  assert.equal(g.gutter, 80);
  assert.equal(g.rail.y, 554);
  assert.equal(g.tiles.posters.pitch, 186, '(162 + 208) / 2 = 185 → even');
  boxesEven(g);
});

test('above 1920 the composition is identical, only scaled (2560×1440@1.5, 3840×2160@1)', () => {
  const base = homeGeometry({ width: 1920, height: 1080 });
  const qhd = homeGeometry({ width: 2560, height: 1440 });
  const uhd = homeGeometry({ width: 3840, height: 2160 });
  assert.equal(uhd.gutter, base.gutter * 2);
  assert.equal(uhd.rail.y, base.rail.y * 2);
  assert.deepEqual(uhd.tiles.posters, { w: 384, h: 576, pitch: 416, top: 1408 });
  assert.equal(qhd.gutter, 128);
  assert.equal(qhd.tiles.posters.pitch, even(208 * 4 / 3));
  // Proportions hold within a pixel of rounding.
  assert.ok(Math.abs(qhd.rail.y / 1440 - base.rail.y / 1080) < 0.002);
  assert.ok(Math.abs(qhd.title.w / 2560 - base.title.w / 1920) < 0.002);
  assert.equal(qhd.density.posters, base.density.posters);
  assert.equal(uhd.density.posters, base.density.posters);
  boxesEven(qhd);
  boxesEven(uhd);
});

test('TV below 1920 wide scales the TV table (720p TVs)', () => {
  const g = homeGeometry({ width: 1280, height: 720, tv: true });
  assert.equal(g.gutter, 80);
  assert.equal(g.rail.y, 416);
  boxesEven(g);
});

test('a taller window gives the stage more picture: rail and panel move down together', () => {
  const base = homeGeometry({ width: 1920, height: 1080 });
  const tall = homeGeometry({ width: 1920, height: 1200 });
  assert.equal(tall.rail.y - base.rail.y, 120);
  assert.equal(tall.title.y - base.title.y, 120);
  assert.equal(tall.tiles.posters.pitch, base.tiles.posters.pitch);
});

test('the music dock lifts the rail and the panel by its height', () => {
  const base = homeGeometry({ width: 1920, height: 1080 });
  const docked = homeGeometry({ width: 1920, height: 1080, dockH: 80 });
  assert.equal(base.rail.y - docked.rail.y, 80);
  assert.equal(base.actions.y - docked.actions.y, 80);
});

test('with the music dock up in a short window the title box gives way at its top: never into the top bar', () => {
  for (const [width, height, dockH] of [[1920, 1080, 160], [1920, 900, 160], [1440, 900, 160], [1470, 880, 96], [1280, 800, 160], [1920, 1080, 0]]) {
    const g = homeGeometry({ width, height, dockH });
    const label = `${width}×${height}, dock ${dockH}`;
    assert.ok(g.title.y >= g.topbar + 24, `${label}: title at ${g.title.y}, top bar ${g.topbar}`);
    assert.ok(g.title.y + g.title.h <= g.facts.y, `${label}: the title box ends above the facts`);
    assert.ok(g.title.fs.every((size) => size > 0), label);
  }
  const free = homeGeometry({ width: 1920, height: 1080 });
  const docked = homeGeometry({ width: 1920, height: 1080, dockH: 160 });
  assert.equal(docked.title.y + docked.title.h, free.title.y + free.title.h - 160 + (docked.facts.y - (free.facts.y - 160)), 'the bottom moves with the facts');
});

test('short windows keep the premise and the buttons longest: people, title height, second line, buttons, then the premise', () => {
  const full = homeGeometry({ width: 1920, height: 1080 });
  assert.equal(full.overview.lines, 2);
  assert.ok(full.people.shown && full.actions.shown && full.progress.shown);
  const noPeople = homeGeometry({ width: 1920, height: 920 });
  assert.equal(noPeople.people.shown, false, 'the people line goes first');
  assert.equal(noPeople.overview.lines, 2);
  assert.equal(noPeople.title.h, full.title.h);
  const smallerTitle = homeGeometry({ width: 1920, height: 880 });
  assert.ok(smallerTitle.title.h < full.title.h, 'then the title box gives way');
  assert.equal(smallerTitle.overview.lines, 2, 'the premise keeps both lines');
  assert.ok(smallerTitle.actions.shown);
  const oneLine = homeGeometry({ width: 1920, height: 840 });
  assert.equal(oneLine.overview.lines, 1);
  assert.ok(oneLine.actions.shown, 'the buttons stay while the premise has one line');
  const smallest = homeGeometry({ width: 1920, height: 800 });
  assert.ok(smallest.title.h < oneLine.title.h, 'the title gives way again before the buttons go');
  assert.ok(smallest.actions.shown);
  const noButtons = homeGeometry({ width: 1920, height: 780 });
  assert.equal(noButtons.actions.shown, false);
  assert.equal(noButtons.overview.lines, 1, 'the premise takes the buttons\' place');
  assert.ok(noButtons.progress.shown);
  const minimal = homeGeometry({ width: 1920, height: 720 });
  assert.equal(minimal.actions.shown, false);
  assert.equal(minimal.overview.lines, 0);
  assert.equal(minimal.progress.shown, false);
  // Slots never collide: facts below the title box, reason below facts, the premise ends where the buttons start or would.
  for (const g of [full, noPeople, smallerTitle, oneLine, smallest, noButtons, minimal]) {
    assert.ok(g.title.y >= g.topbar + 24, `title at ${g.title.y}`);
    assert.ok(g.facts.y >= g.title.y + g.title.h);
    assert.ok(g.reason.y >= g.facts.y + g.facts.lh - 2);
    if (g.overview.lines && !g.actions.shown) assert.ok(g.overview.y + g.overview.lines * g.overview.lh <= g.actions.y + g.actions.h + 1);
    if (g.overview.lines && g.actions.shown) assert.ok(g.overview.y + g.overview.lines * g.overview.lh <= g.actions.y);
  }
});

test('density: ≥ 8 / 7 / 7 posters and ≥ 5 / 4 / 4 landscape titles ≥ 80 % visible', () => {
  assert.ok(homeGeometry({ width: 1920, height: 1080 }).density.posters >= 8);
  assert.ok(homeGeometry({ width: 1280, height: 800 }).density.posters >= 7);
  assert.ok(homeGeometry({ width: 1920, height: 1080, tv: true }).density.posters >= 7);
  assert.ok(homeGeometry({ width: 1920, height: 1080 }).density.landscape >= 5);
  assert.ok(homeGeometry({ width: 1280, height: 800 }).density.landscape >= 4);
  assert.ok(homeGeometry({ width: 1920, height: 1080, tv: true }).density.landscape >= 4);
  assert.equal(visibleTitles({ width: 1000, gutter: 0, w: 100, pitch: 100 }), 10);
  assert.equal(visibleTitles({ width: 970, gutter: 0, w: 100, pitch: 100 }), 9, 'the 10th is 70 % visible');
});

test('title size buckets by length', () => {
  assert.equal(titleSize(7, [64, 52, 44]), 64);
  assert.equal(titleSize(20, [64, 52, 44]), 52);
  assert.equal(titleSize(36, [64, 52, 44]), 44);
});

test('collapsed reason + progress slots: title and facts move down to just above the premise', () => {
  for (const g of [homeGeometry({ width: 1920, height: 1080 }), homeGeometry({ width: 1920, height: 1080, tv: true }), homeGeometry({ width: 1280, height: 800 })]) {
    assert.equal(g.collapse, g.overview.y - g.reason.y);
    assert.equal(g.collapse % 2, 0);
    // Facts end right above the premise, with the same gap as facts → reason when open.
    assert.equal(g.facts.y + g.collapse + g.facts.lh + (g.reason.y - g.facts.y - g.facts.lh), g.overview.y);
  }
});

test('"Previously" (the Continue filmstrip) sits right of the panel column, above the rail heading, or not at all', () => {
  for (const [width, height, tv] of [[1280, 800, false], [1600, 900, false], [1920, 1080, false], [2560, 1440, false], [3840, 2160, false], [1920, 1080, true]]) {
    const g = homeGeometry({ width, height, tv });
    const f = g.filmstrip;
    assert.equal(f.shown, true, `${width}×${height}${tv ? ' TV' : ''}`);
    const left = width - f.right - (f.count * f.w + (f.count - 1) * f.gap);
    assert.ok(left >= g.panel.x + g.panel.w, `${width}×${height}: clear of the panel column (${left} ≥ ${g.panel.x + g.panel.w})`);
    assert.ok(height - f.bottom <= g.rail.y - 8, 'ends above the rail heading');
    for (const value of [f.w, f.gap, f.right, f.bottom]) assert.equal(value % 2, 0, 'even CSS px');
  }
  assert.equal(homeGeometry({ width: 1920, height: 1080 }).filmstrip.w, 160, '160 CSS px at 1920 (a 2:1 reduction of 640 px tiles at DPR 2)');
  assert.equal(homeGeometry({ width: 900, height: 600 }).filmstrip.shown, false, 'too narrow: no strip');
});
