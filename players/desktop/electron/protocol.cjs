'use strict';
// The snacks://app scheme: static renderer files plus the allow-listed API proxy, served from
// the window's own persistent session partition (its HTTP cache keeps immutable artwork across
// launches).

const SCHEME = 'snacks';
const HOST = 'app';
const APP_ORIGIN = `${SCHEME}://${HOST}`;
const PARTITION = 'persist:snacks-player';
// The upstream requests of playback and of the profile's tokens go through a session of their own, for a fast start:
// its own connections to the server, so a create, a PATCH, a progress report, a playlist or a segment never waits
// for a socket that Home's artwork, previews, trickplay sheets or the event stream hold (Chromium keeps 6 per host per
// session; on a cold server artwork took 2–5 s each and a first create sat 7th in line). In memory: nothing it carries is
// cached (every playback answer is no-store).
const PLAYBACK_PARTITION = 'snacks-playback';

// Must run before app 'ready'.
function registerScheme(protocol) {
  protocol.registerSchemesAsPrivileged([{
    scheme: SCHEME,
    privileges: { standard: true, secure: true, supportFetchAPI: true, stream: true, corsEnabled: true },
  }]);
}

function textResponse(status, text) {
  return new Response(text, { status, headers: { 'Content-Type': 'text/plain; charset=utf-8', 'X-Content-Type-Options': 'nosniff' } });
}

/**
 * Builds the protocol handler.
 * @param {{ serveStatic: Function, proxy: { handle: Function } }} deps
 */
function createRequestHandler({ serveStatic, proxy }) {
  return async function handleSnacksRequest(request) {
    let url;
    try { url = new URL(request.url); } catch { return textResponse(400, 'Bad request'); }
    if (url.protocol !== `${SCHEME}:` || url.host !== HOST || url.username || url.password) return textResponse(404, 'Not found');
    try {
      if (url.pathname === '/api' || url.pathname.startsWith('/api/')) {
        if (url.pathname.startsWith('/api/media/v1/')) return await proxy.handle(request);
        return textResponse(404, 'Not found');
      }
      return await serveStatic(request, url);
    } catch {
      // Never surface internals (paths, URLs, tokens) to the page or the logs.
      return textResponse(500, 'Internal error');
    }
  };
}

function installProtocol(ses, handler) {
  ses.protocol.handle(SCHEME, handler);
}

module.exports = { SCHEME, HOST, APP_ORIGIN, PARTITION, PLAYBACK_PARTITION, registerScheme, createRequestHandler, installProtocol };
