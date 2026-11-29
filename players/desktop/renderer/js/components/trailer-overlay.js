// In-app trailer overlay. The renderer draws the chrome: a dim backdrop, the title, a close
// button and a 16:9 stage. The Electron shell places the YouTube embed (its own isolated view,
// electron/trailer.cjs) over the stage and keeps it there as the stage moves (resize, fullscreen).
// Back/Escape (here, or inside the embed), the close button or a click on the backdrop close it, and
// focus returns to the Trailer button (keys.js layer). While it plays it owns the media keys, so
// music pauses and is handed back afterwards (media.js).
//
//   openTrailerOverlay({ key, title });   // one at a time; returns { close() }

import { html, nothing, render } from '../core/render.js';
import { keys, PRIORITY } from '../core/keys.js';
import { shell } from '../core/shell.js';
import { media } from '../core/media.js';
import { focusElement } from '../core/focus.js';
import { reducedMotion } from '../core/motion.js'; // the OS setting or the app's (one flag)
import { icon } from './icons.js';
import { isTv } from '../core/ui-prefs.js';

let current = null;

// Media ownership: the embed's own audio isn't scriptable from here, so play/pause are no-ops;
// stopping (sign-out, media.stopAll) closes the trailer.
const mediaHandle = media.register({
  kind: 'trailer',
  play() {},
  pause() {},
  toggle() {},
  stop: () => current?.close(),
});

function stageRect(stage) {
  const rect = stage.getBoundingClientRect();
  return { x: rect.left, y: rect.top, width: rect.width, height: rect.height };
}

export function openTrailerOverlay({ key, title = '' } = {}) {
  current?.close();
  const host = document.getElementById('layer-overlay');
  const element = document.createElement('div');
  element.className = 'trailer-root';
  host.append(element);

  let state = 'loading'; // loading | failed
  let closed = false;
  let opened = false; // the shell placed the embed
  let frame = 0;
  const cleanups = [];

  const api = { close: () => close() };
  current = api;

  function close({ fromShell = false } = {}) {
    if (closed) return;
    closed = true;
    if (current === api) current = null;
    cancelAnimationFrame(frame);
    for (const fn of cleanups.splice(0)) fn();
    if (opened && !fromShell) shell.closeTrailer().catch(() => {});
    mediaHandle.deactivate();
    layer.pop();
    const finish = () => {
      render(nothing, element);
      element.remove();
    };
    if (reducedMotion()) finish();
    else {
      element.toggleAttribute('data-closing', true);
      setTimeout(finish, 170);
    }
  }

  function fail() {
    opened = false;
    state = 'failed';
    draw();
    const target = element.querySelector('.trailer-message .btn') ?? element.querySelector('.trailer-close');
    if (target) focusElement(target, { reveal: false });
  }

  function openExternally() {
    shell.openTrailer(key).catch(() => {});
    close();
  }

  function draw() {
    if (closed) return;
    const hint = isTv() ? 'Press Back to close' : 'Press Esc to close';
    render(html`
      <div class="trailer-backdrop" @click=${() => close()}></div>
      <section class="trailer" role="dialog" aria-modal="true" aria-label=${title ? `Trailer: ${title}` : 'Trailer'}>
        <header class="trailer-header">
          <div class="trailer-titles">
            <span class="trailer-eyebrow">Trailer</span>
            ${title ? html`<h2 class="trailer-title">${title}</h2>` : nothing}
          </div>
          <button class="btn btn-secondary btn-icon trailer-close" data-look="platter" aria-label="Close trailer" @click=${() => close()}>${icon('close')}</button>
        </header>
        <div class="trailer-stage" data-state=${state}>
          ${state === 'loading' ? html`<span class="spinner spinner-lg" aria-label="Loading the trailer"></span>` : nothing}
          ${state === 'failed' ? html`<div class="trailer-message" role="alert">
              <p>This trailer can't play here right now.</p>
              ${isTv() ? nothing : html`<button class="btn btn-secondary" data-look="platter" @click=${openExternally}>${icon('external')}<span>Watch on YouTube</span></button>`}
            </div>` : nothing}
        </div>
        <p class="trailer-hint">${hint}</p>
      </section>`, element);
  }

  // Keep the embed glued to the stage (window resize, fullscreen, TV mode), once per frame.
  function syncBounds() {
    if (!opened || closed) return;
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(() => {
      const stage = element.querySelector('.trailer-stage');
      if (stage && opened && !closed) shell.setTrailerBounds(stageRect(stage)).catch(() => {});
    });
  }

  async function place() {
    const stage = element.querySelector('.trailer-stage');
    if (!stage || closed) return;
    try {
      await shell.openTrailer(key, stageRect(stage));
      if (closed) {
        shell.closeTrailer().catch(() => {});
        return;
      }
      opened = true;
      syncBounds(); // the stage may have moved while the shell was creating the view
    } catch {
      if (!closed) fail();
    }
  }

  draw();
  const layer = keys.pushLayer({
    name: 'trailer',
    priority: PRIORITY.DIALOG,
    element,
    onBack: () => {
      close();
      return true;
    },
  });
  mediaHandle.activate(); // pauses the music
  // The app itself plays nothing now (the embed's audio is its own page's): clear the OS card
  // rather than leave the paused track on it marked "playing".
  mediaHandle.setMetadata(null);
  mediaHandle.setPlaybackState('none');

  const stage = element.querySelector('.trailer-stage');
  const observer = new ResizeObserver(() => syncBounds());
  observer.observe(stage);
  cleanups.push(() => observer.disconnect());
  const onResize = () => syncBounds();
  window.addEventListener('resize', onResize);
  cleanups.push(() => window.removeEventListener('resize', onResize));
  // Leaving the page some other way (mouse back button, sign-out) takes the trailer with it.
  const onHash = () => close();
  window.addEventListener('hashchange', onHash);
  cleanups.push(() => window.removeEventListener('hashchange', onHash));
  cleanups.push(shell.on('auth-required', () => close()));
  // Closed from inside the embed (Escape/Back there) or failed to load.
  cleanups.push(shell.on('trailer', (event) => {
    if (event?.state !== 'closed' || closed) return;
    if (event.reason === 'failed') fail();
    else close({ fromShell: true });
  }));

  // Focus lands on Close (Enter/OK closes) until the embed takes the keyboard.
  requestAnimationFrame(() => {
    if (closed) return;
    const button = element.querySelector('.trailer-close');
    if (button) focusElement(button, { reveal: false });
    // Place the embed once the entrance fade has settled the stage geometry.
    setTimeout(place, reducedMotion() ? 0 : 120);
  });

  return api;
}
