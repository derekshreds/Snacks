'use strict';
// The application menu template (electron/menu.cjs).
const test = require('node:test');
const assert = require('node:assert/strict');
const { buildMenuTemplate, templateRoles } = require('../electron/menu.cjs');

const FORBIDDEN = ['reload', 'forcereload', 'toggledevtools', 'zoomin', 'zoomout', 'resetzoom', 'viewmenu', 'filemenu', 'editmenu', 'appmenu', 'help'];

test('packaged macOS: app, edit, full screen and window roles only — no reload, DevTools or zoom', () => {
  const template = buildMenuTemplate({ platform: 'darwin', isPackaged: true, appName: 'Snacks Player' });
  const roles = templateRoles(template);
  for (const role of FORBIDDEN) assert.equal(roles.includes(role), false, role);
  // ⌘C/⌘V/⌘X/⌘A/⌘Z in the search and sign-in fields need the Edit roles on macOS.
  for (const role of ['undo', 'redo', 'cut', 'copy', 'paste', 'selectall']) assert.ok(roles.includes(role), role);
  for (const role of ['about', 'hide', 'quit', 'togglefullscreen', 'minimize', 'close']) assert.ok(roles.includes(role), role);
  assert.deepEqual(template.map(menu => menu.label), ['Snacks Player', 'Edit', 'View', 'Window']);
  assert.deepEqual(template[2].submenu, [{ role: 'togglefullscreen' }], 'View holds only full screen');
});

test('packaged Windows and Linux: no application menu at all', () => {
  assert.equal(buildMenuTemplate({ platform: 'win32', isPackaged: true }), null);
  assert.equal(buildMenuTemplate({ platform: 'linux', isPackaged: true }), null);
});

test('unpackaged builds add a Developer menu with reload and DevTools (harness probes click those roles), never zoom', () => {
  for (const platform of ['darwin', 'win32', 'linux']) {
    const template = buildMenuTemplate({ platform, isPackaged: false });
    const developer = template.at(-1);
    assert.equal(developer.label, 'Developer', platform);
    assert.deepEqual(templateRoles([developer]), ['reload', 'forcereload', 'toggledevtools'], platform);
    const roles = templateRoles(template);
    for (const role of ['zoomin', 'zoomout', 'resetzoom']) assert.equal(roles.includes(role), false, `${platform} ${role}`);
  }
  assert.equal(buildMenuTemplate({ platform: 'linux', isPackaged: false }).length, 1, 'only the Developer menu off macOS');
});
