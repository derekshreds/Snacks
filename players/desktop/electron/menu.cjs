'use strict';
// The application menu. Pure: returns a Menu template (role strings only) or null; main.cjs builds it
// with Menu.buildFromTemplate and sets it before the window opens, so Electron's default menu (View › Reload, Force
// Reload, Toggle Developer Tools, Zoom In/Out — real keystrokes reach them, and the zoom persisted per host) never
// exists.
//
// - macOS: the app menu (About, Hide, Quit), Edit (the roles that make ⌘C/⌘V/⌘X/⌘A/⌘Z work in the search and
//   sign-in fields), View with only Enter Full Screen, and Window (⌘M, ⌘W).
// - Windows and Linux: no menu at all in packaged builds (copy and paste work natively there; F11 is handled in
//   main's before-input-event).
// - Unpackaged (npm start, tests): a Developer menu adds Reload, Force Reload and Toggle Developer Tools, so a
//   developer and the harness probes that click those roles keep them. Never zoom: the app lays itself out for the
//   window it has (TV mode is the large-screen size).

const DEVELOPER_ROLES = Object.freeze(['reload', 'forceReload', 'toggleDevTools']);

function developerMenu() {
  return { label: 'Developer', submenu: DEVELOPER_ROLES.map(role => ({ role })) };
}

/**
 * @param {object} options
 * @param {string} options.platform      process.platform
 * @param {boolean} options.isPackaged   app.isPackaged
 * @param {string} [options.appName]
 * @returns {object[] | null}            null = no application menu (Menu.setApplicationMenu(null))
 */
function buildMenuTemplate({ platform, isPackaged, appName = 'Snacks Player' }) {
  if (platform !== 'darwin') return isPackaged ? null : [developerMenu()];
  const template = [
    {
      label: appName,
      submenu: [
        { role: 'about' },
        { type: 'separator' },
        { role: 'hide' },
        { role: 'hideOthers' },
        { role: 'unhide' },
        { type: 'separator' },
        { role: 'quit' },
      ],
    },
    {
      label: 'Edit',
      submenu: [
        { role: 'undo' },
        { role: 'redo' },
        { type: 'separator' },
        { role: 'cut' },
        { role: 'copy' },
        { role: 'paste' },
        { role: 'selectAll' },
      ],
    },
    { label: 'View', submenu: [{ role: 'togglefullscreen' }] },
    {
      label: 'Window',
      role: 'windowMenu',
      submenu: [{ role: 'minimize' }, { role: 'zoom' }, { role: 'close' }, { type: 'separator' }, { role: 'front' }],
    },
  ];
  if (!isPackaged) template.push(developerMenu());
  return template;
}

/** Every role in a template, lower-cased (Electron matches roles case-insensitively), sub-menus included. */
function templateRoles(template) {
  const roles = [];
  const walk = items => {
    for (const item of items || []) {
      if (item.role) roles.push(String(item.role).toLowerCase());
      if (Array.isArray(item.submenu)) walk(item.submenu);
    }
  };
  walk(template);
  return roles;
}

module.exports = { buildMenuTemplate, templateRoles, DEVELOPER_ROLES };
