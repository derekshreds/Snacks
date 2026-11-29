// #/welcome — designed states before there is anything to browse:
//   ?state=no-libraries  the profile can see no libraries (none exist, or no access)
//   ?state=preparing     libraries exist but are still being scanned/matched (live via library.changed)
//   ?state=disabled      the server's media server is switched off
// main.js routes here after activation (checkLibraries) and on server_disabled; this view goes
// Home by itself as soon as there is something to watch.
// Look: the app's empty-state language (a 48 px line icon, a headline, one sentence, one primary action); while the
// library is being prepared the per-library progress bars are the only motion (no pulsing badge).

import { html, repeat, vars } from '../core/render.js';
import { libraryStatus } from '../core/library-status.js';
import { store } from '../core/store.js';
import { session } from '../core/session.js';
import { isAbortError } from '../core/api.js';
import { formatNumber } from '../core/format.js';
import { icon } from '../components/icons.js';

const SCAN_LABEL = {
  scanning: 'Finding files',
  probing: 'Reading media details',
  matching: 'Matching titles and artwork',
  idle: 'Ready',
};

export default {
  title: 'Welcome',

  async mount(ctx) {
    const libraries = store.resource('/libraries');
    const profileName = () => session.activeProfile?.displayName ?? 'this profile';
    let mode = ctx.query.state ?? null;
    let data = libraries.peek() ?? null;
    let checking = false;

    const goHome = () => ctx.navigate('/home', { replace: true });

    async function check() {
      checking = true;
      draw();
      try {
        data = await libraries.load({ signal: ctx.signal, force: true });
        const status = libraryStatus(data);
        if (status.state === 'ready') return goHome();
        mode = status.state;
      } catch (error) {
        if (isAbortError(error)) return;
        mode = error?.code === 'server_disabled' ? 'disabled' : 'error';
      } finally {
        checking = false;
      }
      draw();
    }

    function preparing() {
      const items = data?.items ?? [];
      return html`
        <div class="onboard-icon">${icon('sparkles')}</div>
        <h1 class="onboard-title">Getting your library ready</h1>
        <p class="onboard-lead">Snacks is finding your files and fetching artwork. Titles appear here as soon as they're matched — this page updates by itself.</p>
        <ul class="scan-list">
          ${repeat(items, (library) => library.id, (library) => {
            const scan = library.scan ?? { state: 'idle' };
            const fraction = scan.itemsFound ? Math.min(1, (scan.itemsMatched ?? 0) / scan.itemsFound) : 0;
            return html`<li class="scan-row">
              <div class="scan-row-head">
                <span class="scan-row-name">${icon(library.kind === 'music' ? 'music' : library.kind === 'show' || library.kind === 'tv' ? 'tv' : 'film')}${library.name}</span>
                <span class="scan-row-state">${SCAN_LABEL[scan.state] ?? scan.state}</span>
              </div>
              <div class="progress" ${vars({ '--progress': (scan.state === 'idle' ? 1 : fraction).toFixed(3) })}></div>
              <div class="scan-row-meta">${scan.itemsFound ? `${formatNumber(scan.itemsMatched ?? 0)} of ${formatNumber(scan.itemsFound)} matched` : 'Starting…'}</div>
            </li>`;
          })}
        </ul>`;
    }

    function noLibraries() {
      return html`
        <div class="onboard-icon">${icon('library')}</div>
        <h1 class="onboard-title">Nothing to watch yet</h1>
        <p class="onboard-lead">There are no libraries for ${profileName()}. Either no media library has been added yet, or your admin hasn't shared one with this profile. Libraries are managed in Snacks → Settings → Media Server → Libraries.</p>
        <div class="onboard-actions">
          <button class="btn btn-primary btn-lg" data-autofocus aria-busy=${checking ? 'true' : 'false'} @click=${check}>${icon('refresh')}<span>Check again</span></button>
          <a class="btn btn-secondary btn-lg" href="#/profiles">${icon('users')}<span>Switch profile</span></a>
        </div>`;
    }

    function disabled() {
      const server = session.current.server;
      return html`
        <div class="onboard-icon">${icon('server')}</div>
        <h1 class="onboard-title">Media server is turned off</h1>
        <p class="onboard-lead">${server?.name ?? 'Your Snacks server'} is running, but its media server is switched off. An admin can turn it on in Snacks → Settings → Media Server.</p>
        <div class="onboard-actions">
          <button class="btn btn-primary btn-lg" data-autofocus aria-busy=${checking ? 'true' : 'false'} @click=${check}>${icon('refresh')}<span>Try again</span></button>
          <a class="btn btn-secondary btn-lg" href="#/connect">Change server</a>
        </div>`;
    }

    function failed() {
      return html`
        <div class="onboard-icon">${icon('wifi-off')}</div>
        <h1 class="onboard-title">Can't reach your library</h1>
        <p class="onboard-lead">Check that your Snacks server is running and this device is on the same network.</p>
        <div class="onboard-actions">
          <button class="btn btn-primary btn-lg" data-autofocus aria-busy=${checking ? 'true' : 'false'} @click=${check}>${icon('refresh')}<span>Try again</span></button>
        </div>`;
    }

    function draw() {
      if (ctx.signal.aborted) return;
      const body = mode === 'preparing' ? preparing() : mode === 'disabled' ? disabled() : mode === 'error' ? failed() : mode === 'no-libraries' ? noLibraries() : null;
      ctx.render(html`<div class="welcome">
        <div class="onboard-backdrop" aria-hidden="true"></div>
        <div class="welcome-panel">${body ?? html`<div class="spinner spinner-lg"></div>`}</div>
      </div>`);
    }

    // Live: library.changed invalidates /libraries; re-check while we wait.
    ctx.subscribe(libraries, (next) => {
      data = next;
      const status = libraryStatus(next);
      if (status.state === 'ready') goHome();
      else if (mode !== 'disabled') {
        mode = status.state;
        draw();
      }
    });
    draw();
    if (mode !== 'disabled' || !data) await check();
  },
};

