// Settings nav → content (views/settings-nav.js): Right from each nav item lands in that item's own section.
import test from 'node:test';
import assert from 'node:assert/strict';
import { sectionEntry } from '../../renderer/js/views/settings-nav.js';

// The five sections as Settings renders them (controls in document order); About has none.
const control = (section, label) => ({ section, label });
const SECTIONS = {
  profile: [control('profile', 'Switch profile'), control('profile', 'Sign out')],
  playback: [control('playback', 'Default quality'), control('playback', 'Bandwidth limit'), control('playback', 'Dynamic range'),
    control('playback', 'Subtitle size S'), control('playback', 'Subtitle size M')],
  interface: [control('interface', 'TV mode'), control('interface', 'Reduce motion'), control('interface', 'Previews on Home')],
  server: [control('server', 'Change server')],
  about: [],
};

test('Right from each of the 5 nav items enters that item\'s section at its first control', () => {
  for (const [id, controls] of Object.entries(SECTIONS)) {
    const target = sectionEntry({ controls });
    if (id === 'about') assert.equal(target, null, 'About has no controls: the section is revealed, the nav keeps focus');
    else assert.equal(target?.section, id, `Right from "${id}" lands in the ${id} section`);
    if (controls.length) assert.equal(target, controls[0]);
  }
});

test('Right returns to the control last used in that section', () => {
  const controls = SECTIONS.playback;
  assert.equal(sectionEntry({ controls, remembered: controls[2] }), controls[2]);
});

test('a remembered control from another section (or one re-rendered away) is ignored', () => {
  const controls = SECTIONS.interface;
  assert.equal(sectionEntry({ controls, remembered: SECTIONS.profile[0] }), controls[0]);
  assert.equal(sectionEntry({ controls, remembered: control('interface', 'gone') }), controls[0]);
  assert.equal(sectionEntry({}), null);
});
