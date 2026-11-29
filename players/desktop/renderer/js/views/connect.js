// Connect (first run / change server) and Sign in. Full-screen, no top bar.
//
// Steps:
//   server   — server address with validation, recent servers, designed errors per shell code
//   accounts — the server has no player accounts yet (designed copy + "Check again")
//   signin   — username / password / remember (also "Add profile" from Who's watching?)
// Route: #/connect (server step) and #/connect?step=signin. Session phases drive navigation here
// (main.js); this view only calls session.connect / session.signIn.
//
// Look: fields invert when current (data-look="field"; the leading icon darkens with them through
// data-current-host), recent servers are content rows, "Remember me" is a toggle row like Settings, buttons
// take the platter. Moving focus from code goes through the engine (focusElement), never a bare .focus().

import { html, nothing, live } from '../core/render.js';
import { session, normalizeServerUrl } from '../core/session.js';
import { shell } from '../core/shell.js';
import { focusElement } from '../core/focus.js';
import { alignToDeviceGrid } from '../core/motion.js';
import { icon } from '../components/icons.js';
import { formatWait } from '../core/format.js';
import { signInAutofocus, prefillUsername, handOffNotice } from './connect-model.js';

const RECENT_KEY = 'snacks.recentServers';
const MAX_RECENT = 5;

// ---- Address handling -------------------------------------------------------------------------

function hostOf(url) {
  try {
    return new URL(url).host;
  } catch {
    return url ?? '';
  }
}

function readRecent() {
  try {
    const list = JSON.parse(localStorage.getItem(RECENT_KEY) ?? '[]');
    return Array.isArray(list) ? list.filter((entry) => typeof entry?.url === 'string').slice(0, MAX_RECENT) : [];
  } catch {
    return [];
  }
}

function rememberRecent(url, name) {
  try {
    const list = [{ url, name }, ...readRecent().filter((entry) => entry.url !== url)].slice(0, MAX_RECENT);
    localStorage.setItem(RECENT_KEY, JSON.stringify(list));
  } catch {
    /* storage unavailable: recents are a convenience */
  }
}

/** Designed copy for each connect failure. */
export function connectErrorCopy(error, url) {
  const host = hostOf(url);
  switch (error?.code) {
    case 'unreachable':
      return { title: `Can’t reach ${host}`, body: 'Check the address, make sure Snacks is running, and that this device is on the same network.' };
    case 'not_snacks':
      return { title: 'That isn’t a Snacks server', body: `Something answered at ${host}, but it isn’t Snacks. Double-check the port — Snacks shows its address in Settings → Media Server.` };
    case 'tls':
      return { title: 'Certificate not trusted', body: 'The server’s security certificate isn’t trusted by this device. Use its http:// address on your home network, or install a trusted certificate.' };
    case 'server_disabled':
      return { title: 'Media server is turned off', body: `Snacks is running at ${host}, but its media server is switched off. An admin can turn it on in Snacks → Settings → Media Server.` };
    case 'needs_auth':
      return { title: 'This server needs to let players in', body: 'Snacks answered, but it asks for an admin login before players can connect. An admin can allow player connections in Snacks → Settings → Media Server.' };
    default:
      return { title: 'Couldn’t connect', body: error?.message || 'Something went wrong while connecting. Try again.' };
  }
}

export function signInErrorCopy(error) {
  switch (error?.code) {
    case 'unauthorized':
    case 'bad_request':
      return 'That user name and password didn’t match.';
    case 'device_limit':
      return 'This account is already signed in on the maximum number of devices. Sign out on another device, or ask your admin to raise the limit.';
    case 'unreachable':
      return 'Can’t reach your server right now. Check your connection and try again.';
    case 'server_disabled':
      return 'The media server on this Snacks server is turned off.';
    case 'too_many_attempts':
      // The server throttles repeated failures: this is not a wrong password.
      return `Too many sign-in attempts. Try again in ${formatWait(error.retryAfterSeconds)}.`;
    case 'capacity':
      return `Your server is busy right now. Try again in ${formatWait(error.retryAfterSeconds ?? 5)}.`;
    default:
      return error?.message || 'Couldn’t sign in. Try again.';
  }
}

// ---- View ---------------------------------------------------------------------------------

export default {
  title: (ctx) => (ctx.query.step === 'signin' ? 'Sign in' : 'Connect'),

  mount(ctx) {
    // A remount mid-flow (phase changes navigate) must land on the same step: the "no accounts yet"
    // step comes from the session's last connect result, not from view-local state.
    const pendingAccounts = session.current.connectInfo?.mediaServer?.accountsConfigured === false;
    const state = {
      step: ctx.query.step === 'signin' && session.current.server ? 'signin' : pendingAccounts ? 'accounts' : 'server',
      address: session.current.server?.url ?? '',
      username: '',
      password: '',
      remember: true,
      busy: false,
      error: null, // { title, body } for server, string for sign-in
      // A hand-off's word: a neutral notice — never `error`, so no field is marked invalid before a sign-in fails.
      // It belongs to the sign-in it came with: cleared at ONE site, connect() — the only way
      // back to a sign-in step once Change / Use a different server has left it (a remount for another server reads its own query).
      notice: handOffNotice(ctx.query.reason),
      info: pendingAccounts ? session.current.connectInfo : null, // connect result for the accounts step
      recent: readRecent(),
      storageMode: null,
    };

    // "Who's watching?" sends signed-out profiles here with ?profile=<key>: their user name is prefilled and focus
    // starts on Password. The focus is decided now; the name follows when the shell answers.
    const returning = ctx.query.profile ? session.current.profiles.find((profile) => profile.key === ctx.query.profile) ?? null : null;
    if (returning && state.step === 'signin') {
      session.signInHint(returning.key).then((hint) => {
        if (ctx.signal.aborted) return;
        const username = prefillUsername(hint, state.username);
        if (username !== state.username) {
          state.username = username;
          draw();
          return;
        }
        // No name to offer (rare: the profile signed in meanwhile, or the shell failed): start at User name after all,
        // unless the user already moved on.
        const password = ctx.root.querySelector('#signin-password');
        if (!state.username && password && document.activeElement === password && !state.password) focusField('#signin-username');
      });
    }

    shell.secureStorageMode().then((mode) => {
      state.storageMode = mode;
      // Linux without a keyring: remembering is an explicit opt-in (a remembered sign-in would be kept without a keyring's protection).
      if (mode !== 'keychain') state.remember = false;
      draw();
    }, () => {});

    const focusField = (selector) => requestAnimationFrame(() => {
      const field = ctx.root.querySelector(selector);
      if (field) focusElement(field, { reveal: false });
    });

    async function connect(address = state.address) {
      const normalized = normalizeServerUrl(address);
      if (normalized.error) {
        state.error = { title: 'Check the address', body: normalized.error };
        draw();
        focusField('#server-address');
        return;
      }
      state.address = normalized.url;
      state.busy = true;
      state.error = null;
      state.notice = null; // (a connect leaves the sign-in the hand-off's word spoke of)
      draw();
      try {
        const info = await session.connect(normalized.url);
        // Remember first: on success the session usually moves on to sign-in, which remounts this view.
        rememberRecent(info?.url ?? normalized.url, info?.name ?? null);
        if (ctx.signal.aborted) return;
        state.recent = readRecent();
        state.busy = false;
        if (info?.mediaServer?.accountsConfigured === false) {
          state.step = 'accounts';
          state.info = info;
        } else if (session.current.phase === 'app') {
          // The same server, from inside the app (Change server): the profile in use stays — the user's own connect lands Home, as
          // it did (main.js enterApp does not move the screen on a commit that is not an entry).
          ctx.navigate('/home', { replace: true });
          return;
        } else if (!session.current.profiles.length) {
          state.step = 'signin';
          focusField('#signin-username');
        }
        draw();
      } catch (error) {
        if (ctx.signal.aborted) return;
        state.busy = false;
        state.error = connectErrorCopy(error, normalized.url);
        draw();
      }
    }

    async function signIn() {
      if (!state.username.trim() || !state.password) {
        state.error = 'Enter your user name and password.';
        draw();
        return;
      }
      state.busy = true;
      state.error = null;
      state.notice = null; // (the user acts on it: a failure now speaks for itself)
      draw();
      try {
        await session.signIn({ username: state.username.trim(), password: state.password, remember: state.remember });
        state.password = '';
        state.busy = false;
        // Signed in from inside the app (Add profile): the profile in use stays, so no phase change moves the screen (main.js
        // enterApp goes Home only on an entry): the user's own sign-in lands Home, as it did.
        if (!ctx.signal.aborted && session.current.phase === 'app') {
          ctx.navigate('/home', { replace: true });
          return;
        }
        if (!ctx.signal.aborted) draw();
      } catch (error) {
        if (ctx.signal.aborted) return;
        state.busy = false;
        state.password = '';
        state.error = signInErrorCopy(error);
        draw();
        focusField('#signin-password');
      }
    }

    const leave = () => (session.current.phase === 'app' || session.current.profiles.length ? ctx.back() : null);

    function serverStep() {
      const canCancel = session.current.phase === 'app' || session.current.profiles.length > 0;
      return html`
        <div class="onboard-head">
          <h1 class="onboard-title">${canCancel ? 'Change server' : 'Welcome to Snacks'}</h1>
          <p class="onboard-lead">${canCancel ? 'Connect this player to a different Snacks server.' : 'Your movies, shows and music — beautifully played. Connect to your Snacks server to begin.'}</p>
        </div>
        <form class="onboard-form" novalidate @submit=${(event) => { event.preventDefault(); connect(); }}>
          <div class="field">
            <label class="field-label" for="server-address">Server address</label>
            <div class="input-with-icon" data-current-host>
              ${icon('server')}
              <input class="input" data-look="field" id="server-address" name="server" type="url" inputmode="url" autocomplete="url" spellcheck="false"
                autocapitalize="off" placeholder="http://192.168.1.20:6767" data-autofocus .value=${live(state.address)}
                aria-invalid=${state.error ? 'true' : 'false'} aria-describedby="server-hint"
                @input=${(event) => { state.address = event.target.value; }}>
            </div>
            <p class="field-hint" id="server-hint">Find it in Snacks → Settings → Media Server.</p>
          </div>
          ${state.error ? html`<div class="onboard-error" role="alert">
            ${icon('alert')}<div><strong>${state.error.title}</strong><p>${state.error.body}</p></div>
          </div>` : nothing}
          <button class="btn btn-primary btn-lg btn-block" type="submit" aria-busy=${state.busy ? 'true' : 'false'}>
            <span>Connect</span>${state.busy ? html`<span class="spinner"></span>` : nothing}
          </button>
        </form>
        ${state.recent.length ? html`<div class="onboard-recent">
          <h2 class="onboard-recent-title">Recent servers</h2>
          <div class="onboard-recent-list" data-focus-zone="column">
            ${state.recent.map((entry) => html`<button class="row-button onboard-recent-item" data-look="row" @click=${() => connect(entry.url)}>
              ${icon('server')}<span class="row-button-title"><strong>${entry.name ?? hostOf(entry.url)}</strong><small>${hostOf(entry.url)}</small></span>${icon('chevron-right')}
            </button>`)}
          </div>
        </div>` : nothing}
        ${canCancel ? html`<button class="btn btn-ghost onboard-cancel" @click=${leave}>Cancel</button>` : nothing}`;
    }

    function accountsStep() {
      const name = state.info?.name ?? 'Snacks';
      return html`
        <div class="onboard-head">
          <div class="onboard-icon">${icon('users')}</div>
          <h1 class="onboard-title">No player accounts yet</h1>
          <p class="onboard-lead">${name} is running at ${hostOf(state.address)}, but nobody can sign in yet. An admin can create player accounts in Snacks → Settings → Media Server → Players.</p>
        </div>
        <div class="onboard-actions">
          <button class="btn btn-primary btn-lg" data-autofocus aria-busy=${state.busy ? 'true' : 'false'} @click=${() => connect(state.address)}>
            ${icon('refresh')}<span>Check again</span>
          </button>
          <button class="btn btn-secondary btn-lg" @click=${() => { state.step = 'server'; state.error = null; draw(); }}>Use a different server</button>
        </div>`;
    }

    function signInStep() {
      const server = session.current.server;
      const hasProfiles = session.current.profiles.length > 0;
      const unencrypted = state.storageMode && state.storageMode !== 'keychain';
      // No secure storage at all: nothing can be remembered, so the toggle is off and cannot be turned on.
      const rememberLocked = state.storageMode === 'unavailable';
      const autofocus = signInAutofocus(returning);
      return html`
        <div class="onboard-head">
          <h1 class="onboard-title">${server?.name ? `Sign in to ${server.name}` : 'Sign in'}</h1>
          ${state.notice ? html`<p class="onboard-lead onboard-notice" role="status">${icon('info')}<span>${state.notice}</span></p>` : nothing}
          ${returning && ctx.query.reason !== 'expired' ? html`<p class="onboard-lead">Sign in again to use ${returning.displayName} on this device.</p>` : nothing}
          <p class="onboard-lead onboard-server">${icon('server')}<span>${hostOf(server?.url)}</span>
            <a class="link-quiet" data-look="link" href="#/connect" @click=${(event) => { event.preventDefault(); state.step = 'server'; state.error = null; draw(); }}>Change</a></p>
        </div>
        <form class="onboard-form" novalidate @submit=${(event) => { event.preventDefault(); signIn(); }}>
          <div class="field">
            <label class="field-label" for="signin-username">User name</label>
            <input class="input" data-look="field" id="signin-username" name="username" autocomplete="username" spellcheck="false" autocapitalize="off"
              maxlength="64" ?data-autofocus=${autofocus === 'username'} .value=${live(state.username)} @input=${(event) => { state.username = event.target.value; }}>
          </div>
          <div class="field">
            <label class="field-label" for="signin-password">Password</label>
            <input class="input" data-look="field" id="signin-password" name="password" type="password" autocomplete="current-password" maxlength="1024"
              ?data-autofocus=${autofocus === 'password'} .value=${live(state.password)} aria-invalid=${state.error ? 'true' : 'false'} @input=${(event) => { state.password = event.target.value; }}>
          </div>
          <label class="onboard-toggle" data-current-host ?data-disabled=${rememberLocked}>
            <span id="signin-remember-label">${unencrypted ? 'Remember me on this device (stored unencrypted)' : 'Remember me on this device'}</span>
            <button type="button" class="switch" data-look="toggle" role="switch" aria-checked=${state.remember ? 'true' : 'false'}
              aria-labelledby="signin-remember-label" ?disabled=${rememberLocked}
              @click=${() => { state.remember = !state.remember; draw(); }}></button>
          </label>
          ${state.error ? html`<div class="field-error" role="alert">${icon('alert')}<span>${state.error}</span></div>` : nothing}
          <button class="btn btn-primary btn-lg btn-block" type="submit" aria-busy=${state.busy ? 'true' : 'false'}>
            <span>Sign in</span>${state.busy ? html`<span class="spinner"></span>` : nothing}
          </button>
        </form>
        ${hasProfiles ? html`<button class="btn btn-ghost onboard-cancel" @click=${() => { location.hash = '#/profiles'; }}>${icon('arrow-left')}<span>Back to profiles</span></button>` : nothing}`;
    }

    // The panel is centred in the free height, which can put its top between device pixels (at 1× a half px resamples
    // every icon and glyph in it: the field icon measured 0.91× its reference). After each layout its
    // top is moved onto the device grid with `translate` (separate from the entrance animation's transform).
    let snapFrame = 0;
    function snapPanel() {
      cancelAnimationFrame(snapFrame);
      snapFrame = requestAnimationFrame(() => {
        if (ctx.signal.aborted) return;
        const panel = ctx.root.querySelector('.onboard-panel');
        alignToDeviceGrid(panel);
        // Text above a field (title, lead, labels) can still leave it between device pixels: its icon is aligned too.
        for (const glyph of panel?.querySelectorAll('.input-with-icon > .icon') ?? []) alignToDeviceGrid(glyph);
      });
    }
    ctx.listen(window, 'resize', snapPanel);
    ctx.onCleanup(() => cancelAnimationFrame(snapFrame));

    function draw() {
      if (ctx.signal.aborted) return;
      const body = state.step === 'signin' ? signInStep() : state.step === 'accounts' ? accountsStep() : serverStep();
      ctx.render(html`<div class="onboard">
        <div class="onboard-backdrop" aria-hidden="true"></div>
        <header class="onboard-brand"><img src="assets/snacks-mark.png" alt="" width="36" height="36"><span>snacks</span></header>
        <main class="onboard-panel" data-step=${state.step}>${body}</main>
        <footer class="onboard-foot">Snacks Player${session.current.appVersion ? ` ${session.current.appVersion}` : ''}</footer>
      </div>`);
      snapPanel();
    }

    // Hand-off messages from other flows (a sign-in that ended): state.notice above — a notice, not an error.
    draw();
  },

  onBack() {
    // Nothing behind the first-run screen; elsewhere let the router go back.
    if (session.current.phase === 'connect' || session.current.phase === 'signin') return !session.current.profiles.length;
    return false;
  },
};
