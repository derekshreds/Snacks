// Player chrome templates (lit-html). Pure rendering of the controller's state `s` with handlers `h`;
// time-critical bits (scrubber position, clock, subtitles) bypass this and are painted per frame by
// the controller, so these templates only re-render on real state changes.

import { html, nothing, keyed, vars, ifDefined, ref } from '../../core/render.js';
import { alignToDeviceGrid } from '../../core/motion.js';
import { icon } from '../../components/icons.js';
import { artwork } from '../../components/artwork.js';
import { pickArtwork } from '../../core/images.js';
import { episodeCode, formatClock, joinMeta } from '../../core/format.js';
import { statusLines, STATUS, waitRow } from '../status-model.js';
import './scrubber.js';

/** { title, subtitle } for the top bar (and Media Session). */
export function titlesFor(item) {
  if (!item) return { title: 'Now playing', subtitle: '' };
  if (item.type === 'episode') {
    const show = item.grandparent?.title ?? item.show?.title ?? null;
    const code = episodeCode(item.parentIndex ?? item.season?.index, item.index);
    return { title: show ?? item.title, subtitle: joinMeta([code, show ? item.title : null]) };
  }
  return { title: item.title, subtitle: joinMeta([item.year, item.contentRating]) };
}

// Controls are circular platters: the icon alone at rest over the scrim, a white platter with a
// dark icon when current. No native title tooltips (they look like a web page): aria-label only.
// Play/Pause is the controls' entry (data-autofocus + data-focus-entry): the remote's first arrow from the
// stage, and Down from the scrubber, land on it.
function button({ label, iconName, onClick, className = '', pressed, disabled = false, autofocus = false, text = null, id = null, entry = false }) {
  return html`<button class="player-btn ${className}" data-look="platter" aria-label=${label}
      aria-pressed=${pressed === undefined ? nothing : String(Boolean(pressed))} ?disabled=${disabled}
      ?data-autofocus=${autofocus} ?data-focus-entry=${entry} data-control=${ifDefined(id ?? undefined)}
      data-focus-key=${ifDefined(id ? `player:${id}` : undefined)} @click=${onClick}>
    ${iconName ? icon(iconName) : nothing}${text ? html`<span class="player-btn-text">${text}</span>` : nothing}
  </button>`;
}

// ---- Loading backdrop -----------------------------------------------------------------------------

function backdrop(s, h) {
  const item = s.item;
  const art = pickArtwork(item, 'backdrop') ?? pickArtwork(item, 'thumb');
  const logo = pickArtwork(item, 'logo');
  const { title } = titlesFor(item);
  return html`<div class="player-backdrop" ?data-gone=${s.firstFrame}>
    ${art ? artwork(art, 'backdrop', { eager: true, className: 'player-backdrop-art' }) : nothing}
    <div class="player-backdrop-scrim"></div>
    <div class="player-loading">
      ${logo ? html`<div class="player-loading-logo">${artwork(logo, 'logo', { eager: true, fit: 'contain', alt: title })}</div>`
        : html`<div class="player-loading-title">${title}</div>`}
      ${loadingStatus(s)}
      ${!s.firstFrame && !s.message ? waitActions(s, h) : nothing}
    </div>
  </div>`;
}

/** Before the first frame: the ring and the status (two lines when the server is waited for). */
function loadingStatus(s) {
  const status = statusLines(s.loadingText) ?? STATUS.starting;
  return html`<div class="player-loading-status" ?data-idle=${s.phase !== 'loading'}><span class="player-ring" aria-hidden="true"></span>
    <span class="player-status-lines"><span class="player-status-title">${status.title}</span>${status.text ? html`<span class="player-status-text">${status.text}</span>` : nothing}</span></div>`;
}

// ---- Centre: pulse, buffering ring, paused glyph ---------------------------------------------------

function center(s) {
  const buffering = s.buffering && s.firstFrame && !s.message;
  return html`<div class="player-center" aria-hidden="true">
    ${buffering ? html`<span class="player-ring player-ring--lg"></span>` : nothing}
    ${s.pulse ? keyed(s.pulse.id, html`<span class="player-pulse">${icon(s.pulse.kind, { fill: true })}</span>`) : nothing}
    ${s.paused && s.firstFrame && !buffering && !s.message && !s.stillWatching ? html`<span class="player-paused-glyph">${icon('play', { fill: true })}</span>` : nothing}
  </div>`;
}

// ---- The wait for the server: two calm lines under the ring, then "Try now · Back" (status-model.js) --------------
// The lines are visual (the HUD's live region says them once); the pair is a focus row of its own, OK = Try now. Where
// asking again would not help (the server answered, or the link is the cause: status-model.js busyWaitActions), Back alone —
// the row's entry and primary, as a card's lone Back is; Try is its own part, so Back's
// node (and the remote's focus on it) stays when Try comes or goes.

function waitStatus(s, h) {
  const status = statusLines(s.loadingText);
  if (!status || !s.firstFrame || s.message) return nothing;
  return html`<div class="player-wait">
    <div class="player-status-lines player-wait-lines" aria-hidden="true">
      <span class="player-status-title">${status.title}</span>${status.text ? html`<span class="player-status-text">${status.text}</span>` : nothing}
    </div>
    ${waitActions(s, h)}
  </div>`;
}

/** "Try now · Back", or Back alone (status-model.js waitRow): after the first frame under the lines; before it, under the
 *  loading status (a wait before the first frame offers its Back too). Try is its own part, so Back's node (and
 *  the remote's focus on it) stays when Try comes or goes. */
function waitActions(s, h) {
  if (!s.waitActions) return nothing;
  const [first, second] = waitRow(s.waitActions);
  const button = (b) => html`<button class="btn ${b.primary ? 'btn-primary' : 'btn-secondary'} btn-sm" data-look="platter" data-focus-key=${b.key}
      ?data-autofocus=${b.autofocus} ?data-focus-entry=${b.entry} @click=${b.key === 'player:wait-try' ? s.waitActions.onTry : h.close}><span>${b.key === 'player:wait-try' ? 'Try now' : 'Back'}</span></button>`;
  return html`<div class="player-wait-actions" data-focus-zone="row" data-focus-zone-key="player-wait">
      ${second ? button(first) : nothing}${button(second ?? first)}
    </div>`;
}

// ---- Top bar ----------------------------------------------------------------------------------------

function topBar(s, h) {
  const { title, subtitle } = titlesFor(s.item);
  return html`<header class="player-top" data-focus-zone="row" data-focus-zone-key="player-top" data-focus-down="player-scrubber">
    ${button({ label: 'Back', iconName: 'arrow-left', onClick: h.close, className: 'player-back', id: 'back' })}
    <div class="player-titles">
      <div class="player-title">${title}</div>
      ${subtitle ? html`<div class="player-subtitle">${subtitle}</div>` : nothing}
    </div>
    <span class="spacer"></span>
    ${s.session ? button({ label: s.stats ? 'Hide playback info' : 'Playback info', iconName: 'stats', onClick: h.toggleStats, pressed: s.stats, id: 'stats' }) : nothing}
  </header>`;
}

// ---- Bottom bar ---------------------------------------------------------------------------------------

function qualityText(s) {
  if (!s.session) return '';
  if (s.session.method === 'directPlay') return 'Original';
  return s.quality.auto ? 'Auto' : s.quality.lockedLabel ?? 'Locked';
}

function bottomBar(s, h) {
  const session = s.session;
  const hasNext = Boolean(session?.next);
  return html`<footer class="player-bottom">
    <div class="player-timeline" data-focus-zone="row" data-focus-zone-key="player-scrubber" data-focus-up="player-top" data-focus-down="player-bar">
      <span class="player-time player-time--elapsed tabular">${formatClock(0)}</span>
      <snacks-scrubber .duration=${s.duration} .chapters=${session?.chapters ?? []} .manifest=${s.trickplay}
          .onSeek=${h.seekTo} .onDragChange=${h.dragChange} .onSheetGone=${h.sheetGone}></snacks-scrubber>
      <span class="player-time player-time--remaining tabular">${formatClock(-s.duration)}</span>
    </div>
    <div class="player-controls" data-focus-zone="row" data-focus-zone-key="player-bar" data-focus-memory="off" data-focus-up="player-scrubber">
      ${button({ label: s.paused ? 'Play' : 'Pause', iconName: s.paused ? 'play' : 'pause', onClick: h.toggle, className: 'player-btn--primary', id: 'play', entry: true, autofocus: true })}
      ${button({ label: 'Back 10 seconds', iconName: 'back-ten', onClick: () => h.seekBy(-10), id: 'back10' })}
      ${button({ label: 'Forward 10 seconds', iconName: 'forward-ten', onClick: () => h.seekBy(10), id: 'fwd10' })}
      ${hasNext ? button({ label: 'Next episode', iconName: 'next', onClick: h.next, id: 'next' }) : nothing}
      <div class="player-volume" data-current-host>
        ${button({ label: s.muted ? 'Unmute' : 'Mute', iconName: s.muted || s.volume === 0 ? 'muted' : 'volume', onClick: h.toggleMute, id: 'mute' })}
        <input class="player-volume-slider" data-look="slider" type="range" min="0" max="1" step="0.05" aria-label="Volume"
            .value=${String(s.muted ? 0 : s.volume)} ${vars({ '--level': s.muted ? 0 : s.volume })}
            @input=${(event) => h.setVolume(Number(event.currentTarget.value))}>
      </div>
      <span class="spacer"></span>
      ${button({ label: 'Audio and subtitles', iconName: 'captions', onClick: (event) => h.openTracks(event.currentTarget), pressed: Boolean(s.subtitle), id: 'tracks' })}
      ${session ? button({ label: `Quality: ${qualityText(s)}`, iconName: 'sliders', text: qualityText(s), onClick: (event) => h.openQuality(event.currentTarget), id: 'quality', className: 'player-btn--text' }) : nothing}
      ${button({ label: `Playback speed: ${s.rate}×`, iconName: 'speed', text: s.rate !== 1 ? `${s.rate}×` : null, onClick: (event) => h.openSpeed(event.currentTarget), id: 'speed', className: s.rate !== 1 ? 'player-btn--text' : '' })}
      ${s.pipSupported ? button({ label: s.pip ? 'Exit picture in picture' : 'Picture in picture', iconName: 'pip', onClick: h.togglePip, pressed: s.pip, id: 'pip' }) : nothing}
      ${button({ label: s.fullscreen ? 'Exit full screen' : 'Full screen', iconName: s.fullscreen ? 'shrink' : 'expand', onClick: h.toggleFullscreen, id: 'fullscreen' })}
    </div>
  </footer>`;
}

// ---- Overlays: Skip intro / Skip credits / Up Next ---------------------------------------------------
// One focus zone at a fixed place above the control row (it never moves when the controls show or hide,
// so its text rests untransformed). The Up Next card is an opaque e3 card: the next episode's still,
// what it is, and two platter buttons; while autoplay counts down, a hairline bar fills along the still's
// lower edge (transform only, painted per frame by the controller) and the eyebrow says how long.

/** The card sits right-aligned above the controls, so its place follows its text (otherwise the still sat at half
 *  device px at 1.5×); its buttons follow the text column, which is centred by its text height, and the Play
 *  button's label width (otherwise Play now, Watch credits and the Play icon sat 0.4–0.5 device px off at 1.5×
 *  and 2×). Once laid out and risen (the entrance moves the card, and a child's box includes that), each button's width
 *  is rounded up to whole device px and the card, the button row and each button are moved onto the device grid;
 *  again whenever the card's size changes (the countdown's words). A stable callback: lit calls it per card. */
let upNextWatch = null;
function alignUpNext(element) {
  upNextWatch?.disconnect();
  upNextWatch = null;
  if (!element) return;
  let frame = 0;
  upNextWatch = new ResizeObserver(() => {
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(async () => {
      const rising = element.getAnimations?.() ?? [];
      if (rising.length) await Promise.allSettled(rising.map((animation) => animation.finished));
      if (element.isConnected) snapUpNext(element);
    });
  });
  upNextWatch.observe(element);
}

function snapUpNext(card) {
  const dpr = globalThis.devicePixelRatio || 1;
  const buttons = [...card.querySelectorAll('.upnext-actions > .btn')];
  for (const button of buttons) button.style.minWidth = '';
  const widths = buttons.map((button) => button.getBoundingClientRect().width);
  buttons.forEach((button, index) => { button.style.minWidth = `${Math.ceil(widths[index] * dpr - 0.01) / dpr}px`; });
  alignToDeviceGrid(card);
  alignToDeviceGrid(card.querySelector('.upnext-actions'));
  for (const button of buttons) alignToDeviceGrid(button);
}

function upNextCard(s, h) {
  const next = s.session?.next;
  if (!next) return nothing;
  const art = pickArtwork(next, 'thumb') ?? pickArtwork(next, 'backdrop');
  const code = next.type === 'episode' ? episodeCode(next.parentIndex, next.index) : null;
  const minutes = Number(next.durationSeconds) > 0 ? Math.round(next.durationSeconds / 60) : Number(next.runtimeMinutes) || 0;
  const countdown = s.countdown;
  return html`<section class="upnext" aria-label="Up next" ?data-counting=${Boolean(countdown)} ${ref(alignUpNext)}>
    <div class="upnext-art">
      ${art ? artwork(art, 'thumb', { eager: true }) : html`<div class="upnext-art-fallback">${icon('tv')}</div>`}
      ${countdown ? html`<span class="upnext-progress" aria-hidden="true" ${vars({ '--progress': countdown.fraction })}></span>` : nothing}
    </div>
    <div class="upnext-body">
      <div class="upnext-eyebrow tabular">${countdown ? `Next episode in ${countdown.remaining} s` : 'Up next'}</div>
      <div class="upnext-title">${next.title ?? titlesFor(next).title}</div>
      ${code || minutes ? html`<div class="upnext-meta tabular">${joinMeta([code, minutes ? `${minutes} min` : null])}</div>` : nothing}
      <div class="upnext-actions">
        <button class="btn btn-primary upnext-play" data-look="platter" data-autofocus data-focus-entry data-focus-key="player:upnext-play" @click=${h.playNext}>${icon('play')}<span>Play now</span></button>
        <button class="btn btn-secondary upnext-dismiss" data-look="platter" data-focus-key="player:upnext-dismiss" @click=${h.dismissUpNext}>Watch credits</button>
      </div>
    </div>
  </section>`;
}

function skipButton(kind, label, onClick) {
  return html`<button class="player-pill" data-look="platter" data-skip=${kind} data-focus-key=${`player:skip-${kind}`} @click=${onClick}>
    <span class="player-pill-label">${label}</span>${icon('next')}
  </button>`;
}

function overlays(s, h) {
  if (s.message || s.stillWatching || !s.firstFrame) return html`<div class="player-overlays"></div>`;
  return html`<div class="player-overlays" data-focus-zone="row" data-focus-zone-key="player-overlays">
    ${s.skipIntro !== null ? skipButton('intro', 'Skip intro', h.skipIntro) : nothing}
    ${s.endOverlay === 'skip-credits' ? skipButton('credits', 'Skip credits', h.skipCredits) : nothing}
    ${s.endOverlay === 'up-next' ? upNextCard(s, h) : nothing}
  </div>`;
}

// ---- HUD (volume / seek / speed / subtitles feedback) -----------------------------------------------

function hud(s) {
  // s.announce: a status said once to screen readers only (e.g. the busy line, which sits in the
  // aria-hidden centre); keyed so the same text is not repeated on every render.
  const announce = s.announce ? keyed(s.announce.id, html`<span class="visually-hidden">${s.announce.text}</span>`) : nothing;
  if (!s.hud) return html`<div class="player-hud-slot" aria-live="polite">${announce}</div>`;
  return html`<div class="player-hud-slot" aria-live="polite">${announce}${keyed(s.hud.id, html`<div class="player-hud">
    ${s.hud.icon ? icon(s.hud.icon) : nothing}
    <span>${s.hud.text}</span>
    ${Number.isFinite(s.hud.level) ? html`<span class="player-hud-meter" ${vars({ '--level': s.hud.level })}></span>` : nothing}
  </div>`)}</div>`;
}

// ---- Stats ----------------------------------------------------------------------------------------------
// "Playback info" (I): an opaque e3 panel, label / value rows with tabular figures; the close button is a
// small circular platter like the rest of the chrome.

function stats(s, h) {
  if (!s.stats) return nothing;
  return html`<aside class="player-stats" aria-label="Playback info" data-focus-zone="row" data-focus-zone-key="player-stats">
    <header class="player-stats-header">
      <h2 class="player-stats-title">Playback info</h2>
      <button class="player-btn player-btn--small" data-look="platter" data-focus-key="player:stats-close" aria-label="Close playback info" @click=${h.toggleStats}>${icon('close')}</button>
    </header>
    <dl class="player-stats-rows">
      ${(s.statsRows ?? []).map((row) => html`<div class="player-stats-row"><dt>${row.label}</dt><dd>${row.value}</dd></div>`)}
    </dl>
  </aside>`;
}

// ---- Messages: errors, stream limit, ended sessions, still watching -------------------------------------
// The app's empty/error card design on an opaque card over the dimmed last frame: a 48 px line icon (no
// badge), a title-2 headline, one sentence, one primary platter (it yields while another action is
// current); the actions are one focus zone.

function actionButton(action, index) {
  return html`<button class="btn ${action.primary ? 'btn-primary' : 'btn-secondary'}" data-look="platter"
      data-focus-key=${`player:message-${index}`} ?data-autofocus=${index === 0} ?data-focus-entry=${index === 0}
      ?disabled=${action.disabled} @click=${action.onSelect}>${action.icon ? icon(action.icon) : nothing}<span>${action.label}</span></button>`;
}

function messageCard(s, h) {
  const m = s.message;
  if (s.stillWatching && !m) {
    const { title } = titlesFor(s.item);
    return html`<div class="player-message" role="alertdialog" aria-labelledby="player-message-title" data-kind="still">
      <div class="player-message-card">
        <span class="player-message-icon" aria-hidden="true">${icon('tv')}</span>
        <h2 class="player-message-title" id="player-message-title">Are you still watching${title ? html` <span class="player-message-name">${title}</span>` : ''}?</h2>
        <p class="player-message-text">We paused so you don't miss anything.</p>
        <div class="player-message-actions" data-focus-zone="row" data-focus-zone-key="player-message">
          ${actionButton({ label: 'Continue watching', primary: true, icon: 'play', onSelect: h.continueWatching }, 0)}
          ${actionButton({ label: 'Back to browse', onSelect: h.close }, 1)}
        </div>
      </div>
    </div>`;
  }
  if (!m) return nothing;
  return html`<div class="player-message" role="alertdialog" aria-labelledby="player-message-title" data-kind=${m.kind}>
    <div class="player-message-card">
      <span class="player-message-icon" aria-hidden="true">${icon(m.icon ?? 'alert')}</span>
      <h2 class="player-message-title" id="player-message-title">${m.title}</h2>
      ${m.text ? html`<p class="player-message-text">${m.text}</p>` : nothing}
      ${m.sessions?.length ? html`<ul class="player-sessions" data-focus-zone="column" data-focus-zone-key="player-sessions">
        ${m.sessions.map((entry, index) => html`<li class="player-session">
          <div class="player-session-art">${artwork(pickArtwork(entry.item, 'landscape'), 'thumb', { fallbackIcon: 'film' })}</div>
          <div class="player-session-body">
            <div class="player-session-title">${titlesFor(entry.item).title}</div>
            <div class="player-session-device">${entry.deviceName ?? 'Another device'}</div>
          </div>
          <button class="btn btn-secondary btn-sm" data-look="platter" data-focus-key=${`player:session-${index}`} ?disabled=${entry.stopping} @click=${() => h.stopOther(entry)}>${entry.stopping ? 'Stopping…' : 'Stop'}</button>
        </li>`)}
      </ul>` : nothing}
      <div class="player-message-actions" data-focus-zone="row" data-focus-zone-key="player-message">
        ${(m.actions ?? []).map((action, index) => actionButton(action, index))}
      </div>
    </div>
  </div>`;
}

/** The whole player UI. */
export function playerTemplate(s, h) {
  return html`
    ${backdrop(s, h)}
    <div class="player-hit" @click=${h.surfaceClick} @dblclick=${h.surfaceDoubleClick}></div>
    ${center(s)}
    ${waitStatus(s, h)}
    <div class="player-chrome" ?inert=${!s.controls} aria-hidden=${s.controls ? 'false' : 'true'}>
      <div class="player-scrim player-scrim--top"></div>
      <div class="player-scrim player-scrim--bottom"></div>
      ${topBar(s, h)}
      ${s.session && s.firstFrame && !s.message ? bottomBar(s, h) : nothing}
    </div>
    ${overlays(s, h)}
    ${hud(s)}
    ${stats(s, h)}
    ${messageCard(s, h)}`;
}
