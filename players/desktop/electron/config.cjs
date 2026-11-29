'use strict';
// Launch configuration from the environment (developer, demo and test switches).
//
//   SNACKS_PLAYER_DATA_DIR            absolute userData directory (isolated profile)
//   SNACKS_PLAYER_DEMO_DATA_DIR       legacy alias of SNACKS_PLAYER_DATA_DIR (scripts/demo.mjs)
//   SNACKS_PLAYER_DEMO_SERVER_URL     loopback server to connect to and sign in at startup
//   SNACKS_PLAYER_DEMO_USERNAME       demo account (default "demo")
//   SNACKS_PLAYER_DEMO_PASSWORD       demo password
//   SNACKS_PLAYER_WINDOW              "hidden" | "offscreen" (tests; default shows the window)
//   SNACKS_PLAYER_SMOKE=1             serve electron/smoke/ over renderer/ (unpackaged test builds only)

const path = require('node:path');
const { isLoopbackServer } = require('./security.cjs');

function readConfig(env, { isPackaged = false } = {}) {
  const dataDir = env.SNACKS_PLAYER_DATA_DIR || env.SNACKS_PLAYER_DEMO_DATA_DIR || null;
  if (dataDir !== null && !path.isAbsolute(dataDir)) throw new Error('SNACKS_PLAYER_DATA_DIR must be an absolute directory.');

  let demo = null;
  if (env.SNACKS_PLAYER_DEMO_SERVER_URL) {
    // Credentials are only ever auto-submitted to a local server with an isolated profile.
    if (!isLoopbackServer(env.SNACKS_PLAYER_DEMO_SERVER_URL) || !dataDir) {
      throw new Error('Demo mode requires a loopback server and an absolute isolated profile directory.');
    }
    demo = {
      serverUrl: env.SNACKS_PLAYER_DEMO_SERVER_URL,
      username: env.SNACKS_PLAYER_DEMO_USERNAME || 'demo',
      password: env.SNACKS_PLAYER_DEMO_PASSWORD || '',
    };
  }

  const windowMode = ['hidden', 'offscreen'].includes(env.SNACKS_PLAYER_WINDOW) ? env.SNACKS_PLAYER_WINDOW : 'shown';
  const smoke = !isPackaged && env.SNACKS_PLAYER_SMOKE === '1';
  return { dataDir, demo, windowMode, smoke };
}

module.exports = { readConfig };
