// Settings: Profile · Playback · Interface · Server · About.
//
// Preference ownership:
//   server, per user  GET/PUT /me/preferences  { audioLanguage, subtitleLanguage, subtitleMode, subtitleType, autoForcedSubtitles,
//                     autoplayNext }
//   device, per profile  shell.prefs profile   { quality, maxBitrate, subtitleSize, subtitleBackground }
//   device, global       shell.prefs device    { tvMode, reduceMotion, volume, muted, dynamicRange }
// Values (the video player reads these): quality 'auto'|'original'|'2160'|'1080'|'720'|'480'; maxBitrate bps|null;
// subtitleSize 'small'|'medium'|'large'|'xlarge'; subtitleBackground 'none'|'shadow'|'box';
// dynamicRange 'auto' (follow the display) | 'sdr' (always ask for SDR; the server tone-maps HDR).

import { html, nothing, repeat, vars } from '../core/render.js';
import { api, isAbortError } from '../core/api.js';
import { shell } from '../core/shell.js';
import { session } from '../core/session.js';
import { languageName, formatBitrate } from '../core/format.js';
import { focusElement, focusables, scrollPageTo, chromeInsets, onCurrentChange, revealElement } from '../core/focus.js';
import { attachPlatter } from '../core/platter.js';
import { uiPrefs } from '../core/ui-prefs.js';
import { safeColor } from '../core/images.js';
import { avatar } from '../components/avatar.js';
import { icon } from '../components/icons.js';
import { openMenu } from '../components/menu.js';
import { confirmDialog } from '../components/sheet.js';
import { toast, toastError } from '../components/toast.js';
import { skeletonLines } from '../components/skeleton.js';
import { sectionEntry } from './settings-nav.js';
import { updateStatusText, autoUpdateText } from '../core/update-model.js';

export const QUALITY_OPTIONS = [
  { value: 'auto', label: 'Auto', hint: 'Adapts to your network' },
  { value: 'original', label: 'Original', hint: 'No conversion when possible' },
  { value: '2160', label: '4K (2160p)' },
  { value: '1080', label: '1080p' },
  { value: '720', label: '720p' },
  { value: '480', label: '480p' },
];
const BITRATE_OPTIONS = [null, 40e6, 20e6, 12e6, 8e6, 4e6, 2e6];
const DYNAMIC_RANGE_OPTIONS = [
  { value: 'auto', label: 'Match this display', hint: 'HDR when the display shows it' },
  { value: 'sdr', label: 'Always SDR', hint: 'Your server tone-maps HDR titles' },
];
const SUBTITLE_MODES = [
  { value: 'foreign', label: 'Only for foreign audio' },
  { value: 'always', label: 'Always' },
  { value: 'forced', label: 'Forced only' },
  { value: 'never', label: 'Off' },
];
// Which kind of subtitle track is picked first (in the subtitle language; the other kinds there are the fallbacks).
const SUBTITLE_TYPES = [
  { value: 'regular', label: 'Regular' },
  { value: 'sdh', label: 'SDH' },
  { value: 'forced', label: 'Forced' },
];
const LANGUAGES = ['eng', 'spa', 'fre', 'ger', 'ita', 'por', 'jpn', 'kor', 'chi', 'rus', 'hin', 'ara', 'dut', 'swe', 'nor', 'dan', 'fin', 'pol', 'tur'];
const SUBTITLE_SIZES = [
  { value: 'small', label: 'S' },
  { value: 'medium', label: 'M' },
  { value: 'large', label: 'L' },
  { value: 'xlarge', label: 'XL' },
];
const SUBTITLE_BACKGROUNDS = [
  { value: 'none', label: 'None' },
  { value: 'shadow', label: 'Shadow' },
  { value: 'box', label: 'Box' },
];
const SECTIONS = [
  { id: 'profile', label: 'Profile', icon: 'user' },
  { id: 'playback', label: 'Playback', icon: 'film' },
  { id: 'interface', label: 'Interface', icon: 'tv' },
  { id: 'server', label: 'Server', icon: 'server' },
  { id: 'updates', label: 'Updates', icon: 'refresh' },
  { id: 'about', label: 'About', icon: 'info' },
];

function hostOf(url) {
  try {
    return new URL(url).host;
  } catch {
    return url ?? '';
  }
}

// ---- Controls ---------------------------------------------------------------------------

// Focus: the nav is a column ("settings-nav": Down at its end stays, Up goes to the top
// bar); every content zone leaves Left to the nav item of the section that contains the control.
// One focusable per row (its control); the row shows a soft fill while its control is current.
// Content zones have no memory of their own (data-focus-memory="off"): moving down the page enters the next
// group at its nearest control, never at one remembered further down (Down from "Switch profile" used to land on
// "Subtitle language", seven rows below). Coming back from the nav is remembered per section (enterSection).
// A segmented control is entered at its selected option, like a radio group.
const CONTENT_ZONE = { left: 'settings-nav' };

function row({ title, sub = null, control, id, key = null }) {
  return html`<div class="list-row" data-current-host id=${id ?? nothing} data-focus-key=${key ?? nothing}>
    <div class="list-row-text"><div class="list-row-title">${title}</div>${sub ? html`<div class="list-row-sub">${sub}</div>` : nothing}</div>
    ${control}
  </div>`;
}

function toggle(label, checked, onChange) {
  return html`<button class="switch" data-look="toggle" role="switch" aria-checked=${checked ? 'true' : 'false'} aria-label=${label}
    @click=${() => onChange(!checked)}></button>`;
}

function select(label, options, value, onChange) {
  const current = options.find((option) => option.value === value) ?? options[0];
  return html`<button class="select-button" data-look="platter" aria-haspopup="menu" aria-label="${label}: ${current.label}"
      @click=${(event) => openMenu({
        anchor: event.currentTarget,
        label,
        items: options.map((option) => ({ label: option.label, hint: option.hint, checked: option.value === current.value, onSelect: () => onChange(option.value) })),
      })}>
    <span>${current.label}</span>${icon('chevron-down')}
  </button>`;
}

function segmented(label, options, value, onChange) {
  return html`<div class="segmented" role="radiogroup" aria-label=${label} data-focus-zone="row" data-focus-memory="off" data-focus-open-ends
      data-focus-left=${CONTENT_ZONE.left}>
    ${options.map((option) => html`<button role="radio" data-look="platter-item" aria-checked=${option.value === value ? 'true' : 'false'}
      ?data-focus-entry=${option.value === value} aria-label=${option.aria ?? option.label} @click=${() => onChange(option.value)}>${option.label}</button>`)}
  </div>`;
}

// ---- View ---------------------------------------------------------------------------------

export default {
  title: 'Settings',

  async mount(ctx) {
    const state = {
      server: null, // /me/preferences
      serverError: null,
      sessions: null,
      storageMode: null,
      update: null, // the shell's self-update state (electron/updater.cjs), null until it answers
    };

    const languageOptions = (emptyLabel) => [
      { value: null, label: emptyLabel },
      ...LANGUAGES.map((code) => ({ value: code, label: languageName(code) })).sort((a, b) => a.label.localeCompare(b.label)),
    ];

    async function saveServer(patch) {
      const previous = state.server;
      state.server = { ...state.server, ...patch };
      draw();
      try {
        const saved = await api.put('/me/preferences', state.server, { signal: ctx.signal });
        if (saved && typeof saved === 'object') state.server = { ...state.server, ...saved };
        draw();
      } catch (error) {
        if (isAbortError(error)) return;
        state.server = previous;
        draw();
        toastError(error, 'Couldn’t save that setting.');
      }
    }

    async function saveShell(partial) {
      // TV mode / text size changes reflow the page: keep the control the user just used in view.
      const control = document.activeElement;
      try {
        await shell.prefs.set(partial);
      } catch (error) {
        toastError(error, 'Couldn’t save that setting.');
      }
      draw();
      if (partial.device && control?.isConnected) requestAnimationFrame(() => revealElement(control, { behavior: 'instant' }));
    }

    async function stopSession(entry) {
      try {
        await api.del(`/me/sessions/${encodeURIComponent(entry.sessionId)}`, { signal: ctx.signal });
        state.sessions = state.sessions.filter((candidate) => candidate.sessionId !== entry.sessionId);
        toast(`Stopped playback on ${entry.deviceName}`, { kind: 'success' });
        draw();
      } catch (error) {
        if (!isAbortError(error)) toastError(error, 'Couldn’t stop that stream.');
      }
    }

    async function signOut() {
      const profile = session.activeProfile;
      const ok = await confirmDialog({
        title: `Sign out ${profile?.displayName ?? ''}?`.trim(),
        message: 'You’ll need your password to use this profile on this device again. Household profiles added by the same sign-in are signed out too.',
        confirmLabel: 'Sign out',
        destructive: true,
      });
      if (!ok) return;
      try {
        await session.signOut(profile?.key);
      } catch (error) {
        toastError(error, 'Couldn’t sign out.');
      }
    }

    let activeSection = SECTIONS[0].id;

    // The engine's page tween, never native smooth scrolling.
    const jump = (id) => {
      const section = ctx.root.querySelector(`#settings-${id}`);
      if (!section) return;
      setActive(id);
      scrollPageTo(window.scrollY + section.getBoundingClientRect().top - chromeInsets().top - 24);
      const first = section.querySelector('button, a[href], input');
      if (first) focusElement(first, { reveal: false });
    };

    // The nav enters at (and rests its grey platter on) the section that holds the control in use.
    function setActive(id) {
      if (!id) return;
      activeSection = id;
      for (const item of ctx.root.querySelectorAll('.settings-nav-item')) {
        const active = item.dataset.section === id;
        item.toggleAttribute('data-focus-entry', active);
        // The section in view, for assistive tech and forced colours (base.css marks it there).
        if (active) item.setAttribute('aria-current', 'true');
        else item.removeAttribute('aria-current');
      }
      navPlatter?.update();
    }
    const lastControl = new Map(); // section id → the control last current in it (Right from the nav returns there)
    const offCurrent = onCurrentChange((element) => {
      const section = element?.closest?.('.settings-content .settings-section');
      if (!section || !ctx.root.contains(section)) return;
      const id = section.id.replace(/^settings-/, '');
      lastControl.set(id, element);
      setActive(id);
    });
    ctx.onCleanup(offCurrent);

    // Right on a nav item enters its own section (settings-nav.js): the control last used there, else the first;
    // a section with no controls (About) is revealed and the nav keeps focus.
    function enterSection(id) {
      const section = ctx.root.querySelector(`#settings-${id}`);
      if (!section) return false;
      const target = sectionEntry({ controls: focusables(section), remembered: lastControl.get(id) });
      // Entering a section shows it from its heading (as a click on the nav does) when the target fits below it;
      // a control deeper than one screen is revealed on its own.
      const top = section.getBoundingClientRect().top;
      const band = window.innerHeight - chromeInsets().top - chromeInsets().bottom - 24 - 32;
      const fits = !target || target.getBoundingClientRect().bottom - top <= band;
      if (fits) scrollPageTo(window.scrollY + top - chromeInsets().top - 24);
      if (target) return focusElement(target, { reveal: !fits, source: 'key' });
      return true;
    }
    ctx.page = {
      key(event) {
        if (event.key !== 'ArrowRight' || event.altKey || event.metaKey || event.ctrlKey || event.shiftKey) return false;
        const item = document.activeElement?.closest?.('.settings-nav-item');
        // A caret the pointer left hidden: the engine's first press shows it, so leave that press alone.
        if (!item || !ctx.root.contains(item) || !item.hasAttribute('data-current')) return false;
        return enterSection(item.dataset.section);
      },
    };

    function profileSection() {
      const profile = session.activeProfile;
      const server = session.current.server;
      return html`<section class="settings-section" id="settings-profile" data-focus-section>
        <h2 class="settings-heading">Profile</h2>
        <div class="settings-profile" ${vars({ '--profile-color': safeColor(profile?.avatar?.color) })}>
          ${avatar(profile, { size: 'lg' })}
          <div class="settings-profile-text">
            <div class="settings-profile-name">${profile?.displayName ?? 'Profile'}</div>
            <div class="list-row-sub">Signed in on ${server?.name ?? hostOf(server?.url)}${profile?.hasPin ? ' · PIN protected' : ''}${profile?.restricted ? ' · Restricted' : ''}</div>
          </div>
          <div class="settings-profile-actions" data-focus-zone="row" data-focus-memory="off" data-focus-open-ends data-focus-left=${CONTENT_ZONE.left}>
            <a class="btn btn-secondary" href="#/profiles">${icon('users')}<span>Switch profile</span></a>
            <button class="btn btn-danger" @click=${signOut}>${icon('sign-out')}<span>Sign out</span></button>
          </div>
        </div>
        <h3 class="settings-subheading">Streaming on your account</h3>
        <div class="list-group" data-focus-zone="column" data-focus-memory="off" data-focus-left=${CONTENT_ZONE.left}>
          ${state.sessions === null
            ? html`<div class="list-row"><div class="list-row-text">${skeletonLines(2)}</div></div>`
            : state.sessions.length
              ? repeat(state.sessions, (entry) => entry.sessionId, (entry) => row({
                title: entry.item?.title ?? 'Something',
                sub: `${entry.deviceName} · ${entry.method === 'transcode' ? 'Converting' : entry.method === 'directStream' ? 'Direct stream' : 'Direct play'}`,
                control: html`<button class="btn btn-ghost btn-sm" @click=${() => stopSession(entry)}>Stop</button>`,
              }))
              : row({ title: 'Nothing else is playing', sub: 'Streams from your other devices show up here.', control: icon('devices') })}
        </div>
      </section>`;
    }

    function playbackSection() {
      const prefs = shell.prefs.get().profile;
      const server = state.server;
      const size = prefs.subtitleSize ?? 'medium';
      const background = prefs.subtitleBackground ?? 'shadow';
      return html`<section class="settings-section" id="settings-playback" data-focus-section>
        <h2 class="settings-heading">Playback</h2>
        <div class="list-group" data-focus-zone="column" data-focus-memory="off" data-focus-left=${CONTENT_ZONE.left}>
          ${row({
            title: 'Default quality',
            sub: 'On this device for this profile. Auto picks the best quality your network allows.',
            control: select('Default quality', QUALITY_OPTIONS, prefs.quality ?? 'auto', (value) => saveShell({ profile: { quality: value } })),
          })}
          ${row({
            title: 'Bandwidth limit',
            sub: 'Caps streaming bitrate, e.g. on a slow connection.',
            control: select('Bandwidth limit', BITRATE_OPTIONS.map((value) => ({ value, label: value ? formatBitrate(value) : 'No limit' })),
              prefs.maxBitrate ?? null, (value) => saveShell({ profile: { maxBitrate: value } })),
          })}
          ${row({
            title: 'Dynamic range',
            sub: `On this device. ${globalThis.matchMedia?.('(dynamic-range: high)').matches ? 'This display shows HDR.' : 'This display is SDR, so HDR titles are always tone-mapped.'}`,
            control: select('Dynamic range', DYNAMIC_RANGE_OPTIONS, shell.prefs.get().device.dynamicRange ?? 'auto', (value) => saveShell({ device: { dynamicRange: value } })),
          })}
          ${server ? html`
            ${row({ title: 'Autoplay next episode', sub: 'Starts the next episode after a short countdown.', control: toggle('Autoplay next episode', server.autoplayNext !== false, (value) => saveServer({ autoplayNext: value })) })}
            ${row({ title: 'Audio language', sub: 'Preferred when a title has several audio tracks.', control: select('Audio language', languageOptions('Original language'), server.audioLanguage ?? null, (value) => saveServer({ audioLanguage: value })) })}
            ${row({ title: 'Subtitles', control: select('Subtitles', SUBTITLE_MODES, server.subtitleMode ?? 'foreign', (value) => saveServer({ subtitleMode: value })) })}
            ${row({ title: 'Subtitle language', control: select('Subtitle language', languageOptions('Same as audio'), server.subtitleLanguage ?? null, (value) => saveServer({ subtitleLanguage: value })) })}
            ${row({ title: 'Preferred subtitles', sub: 'Which kind to pick in your subtitle language: regular, SDH (for the deaf and hard of hearing) or forced. The other kinds there stand in when it has none.',
              control: select('Preferred subtitles', SUBTITLE_TYPES, server.subtitleType ?? 'regular', (value) => saveServer({ subtitleType: value })) })}
            ${'autoForcedSubtitles' in server ? row({ title: 'Auto-select forced subtitles', sub: 'Forced subtitles translate foreign-language parts. Off: they show only when you pick them, so image-based ones never make your server transcode to burn them in.',
              control: toggle('Auto-select forced subtitles', server.autoForcedSubtitles !== false, (value) => saveServer({ autoForcedSubtitles: value })) }) : nothing}`
          : state.serverError
            ? row({ title: 'Language and autoplay settings are unavailable', sub: state.serverError, control: html`<button class="btn btn-ghost btn-sm" @click=${loadServerPrefs}>Retry</button>` })
            : html`<div class="list-row"><div class="list-row-text">${skeletonLines(3)}</div></div>`}
        </div>
        <h3 class="settings-subheading">Subtitle appearance</h3>
        <div class="list-group">
          <div class="subtitle-preview" data-size=${size} data-background=${background} aria-hidden="true">
            <span>The night is dark, and the city never sleeps.</span>
          </div>
          ${row({ title: 'Size', control: segmented('Subtitle size', SUBTITLE_SIZES.map((option) => ({ ...option, aria: option.value })), size, (value) => saveShell({ profile: { subtitleSize: value } })) })}
          ${row({ title: 'Background', control: segmented('Subtitle background', SUBTITLE_BACKGROUNDS, background, (value) => saveShell({ profile: { subtitleBackground: value } })) })}
        </div>
      </section>`;
    }

    function interfaceSection() {
      const device = shell.prefs.get().device;
      return html`<section class="settings-section" id="settings-interface" data-focus-section>
        <h2 class="settings-heading">Interface</h2>
        <div class="list-group" data-focus-zone="column" data-focus-memory="off" data-focus-left=${CONTENT_ZONE.left}>
          ${row({ title: 'TV mode', sub: 'Larger text, remote-friendly navigation and an on-screen keyboard. For a TV or projector.', control: toggle('TV mode', Boolean(device.tvMode), (value) => saveShell({ device: { tvMode: value } })) })}
          ${row({ title: 'Reduce motion', sub: 'Turns off animations and transitions. Your system setting also applies.', control: toggle('Reduce motion', Boolean(device.reduceMotion), (value) => saveShell({ device: { reduceMotion: value } })) })}
          ${row({ title: 'Previews on Home', sub: 'Plays a short, silent preview when you rest on a title that has one. Never when motion is reduced.', key: 'settings:interface:home-previews',
            control: toggle('Previews on Home', uiPrefs.get('homePreviews') !== 'off', (value) => { uiPrefs.set('homePreviews', value ? 'on' : 'off'); draw(); }) })}
          ${row({ title: 'High-visibility focus', sub: 'Adds a white outline to whatever is selected, on this device.', key: 'settings:interface:hv-focus',
            control: toggle('High-visibility focus', uiPrefs.get('highVisibilityFocus') === true, (value) => { uiPrefs.set('highVisibilityFocus', value); draw(); }) })}
          ${row({ title: 'Navigation sounds', sub: 'A soft tick when the arrow keys or a remote move the cursor.', key: 'settings:interface:navigation-sounds',
            control: toggle('Navigation sounds', uiPrefs.get('navigationSounds') !== false, (value) => { uiPrefs.set('navigationSounds', value); draw(); }) })}
        </div>
        <h3 class="settings-subheading">Keyboard shortcuts</h3>
        <div class="list-group shortcuts">
          ${[
            ['Search', html`<kbd>/</kbd> <kbd>⌘K</kbd>`],
            ['Back', html`<kbd>Esc</kbd> <kbd>⌫</kbd>`],
            ['Play / pause', html`<kbd>Space</kbd> <kbd>K</kbd>`],
            ['Seek 10 seconds', html`<kbd>←</kbd> <kbd>→</kbd> <kbd>J</kbd> <kbd>L</kbd>`],
            ['Volume', html`<kbd>↑</kbd> <kbd>↓</kbd> <kbd>M</kbd>`],
            ['Fullscreen · Subtitles · Next', html`<kbd>F</kbd> <kbd>C</kbd> <kbd>N</kbd>`],
          ].map(([label, keysTemplate]) => row({ title: label, control: html`<span class="shortcut-keys">${keysTemplate}</span>` }))}
        </div>
      </section>`;
    }

    function serverSection() {
      const server = session.current.server;
      const storage = {
        keychain: 'Sign-ins are encrypted with your system keychain.',
        basic_text: 'This system has no keychain, so remembered sign-ins are stored unencrypted.',
        unavailable: 'Sign-ins are kept only until you quit.',
      }[state.storageMode] ?? '';
      return html`<section class="settings-section" id="settings-server" data-focus-section>
        <h2 class="settings-heading">Server</h2>
        <div class="list-group" data-focus-zone="column" data-focus-memory="off" data-focus-left=${CONTENT_ZONE.left}>
          ${row({ title: server?.name ?? 'Snacks', sub: `${server?.url ?? ''}${server?.version ? ` · version ${server.version}` : ''}`,
            control: html`<a class="btn btn-secondary btn-sm" href="#/connect">Change server</a>` })}
          ${storage ? row({ title: 'Saved sign-ins', sub: storage, control: icon(state.storageMode === 'keychain' ? 'shield' : 'alert') }) : nothing}
        </div>
      </section>`;
    }

    function updatesSection() {
      const device = shell.prefs.get().device;
      const update = state.update;
      const version = session.current.appVersion;
      const selfUpdate = update?.selfUpdate === true;
      let action = nothing;
      if (update?.status === 'ready' && selfUpdate) {
        action = html`<button class="btn btn-primary btn-sm" data-focus-key="settings:updates:restart"
          @click=${() => shell.updates.restart().catch((error) => toastError(error, 'Couldn’t restart into the update.'))}>Restart</button>`;
      } else if (update?.status === 'available') {
        action = html`<button class="btn btn-secondary btn-sm" data-focus-key="settings:updates:download"
          @click=${() => shell.updates.download().catch((error) => toastError(error, 'Couldn’t open the download page.'))}>Download</button>`;
      }
      return html`<section class="settings-section" id="settings-updates" data-focus-section>
        <h2 class="settings-heading">Updates</h2>
        <div class="list-group" data-focus-zone="column" data-focus-memory="off" data-focus-left=${CONTENT_ZONE.left}>
          ${row({ title: version ? `Snacks Player ${version}` : 'Snacks Player', sub: updateStatusText(update, device) || null, control: action })}
          ${row({ title: 'Check for updates', sub: 'Looks for a new Snacks Player when it starts and every few hours. Nothing that identifies you or this device is sent.',
            key: 'settings:updates:check',
            control: toggle('Check for updates', device.updateCheck !== false, (value) => saveShell({ device: { updateCheck: value } })) })}
          ${row({ title: 'Install updates automatically', sub: autoUpdateText(update), key: 'settings:updates:auto',
            control: selfUpdate ? toggle('Install updates automatically', device.autoUpdate === true, (value) => saveShell({ device: { autoUpdate: value } })) : nothing })}
        </div>
      </section>`;
    }

    function aboutSection() {
      const version = session.current.appVersion;
      return html`<section class="settings-section" id="settings-about" data-focus-section>
        <h2 class="settings-heading">About</h2>
        <div class="list-group">
          ${row({ title: 'Snacks Player', sub: `${version ? `Version ${version} · ` : ''}${session.current.platform ?? ''}`, control: html`<img class="settings-mark" src="assets/snacks-mark.png" alt="" width="40" height="40">` })}
          <div class="list-row settings-credit">
            <img class="tmdb-logo" src="assets/tmdb.svg" alt="The Movie Database (TMDB)" width="140" height="18">
            <p class="list-row-sub">This product uses the TMDB API but is not endorsed or certified by TMDB. Movie and TV metadata and artwork come from The Movie Database.</p>
            <p class="list-row-sub">Music information from MusicBrainz; artwork from fanart.tv, TheAudioDB and the Cover Art Archive.</p>
          </div>
        </div>
      </section>`;
    }

    let navPlatter = null;
    // Segmented controls' platters, destroyed with their group or the page: each one holds a focus subscription and a
    // ResizeObserver, and a WeakMap that nothing cleared would keep them (and through them the whole detached page) alive
    // after every visit (the popover.js pattern).
    const segmentPlatters = new Map();

    /** Sliding highlights: the nav (vertical) and each segmented control (horizontal). */
    function platters() {
      const nav = ctx.root.querySelector('.settings-nav');
      if (nav && navPlatter?.container !== nav) {
        navPlatter?.destroy();
        navPlatter = attachPlatter(nav, {
          orientation: 'vertical',
          items: () => [...nav.querySelectorAll('.settings-nav-item')],
          selected: () => nav.querySelector(`.settings-nav-item[data-section="${activeSection}"]`),
        });
        navPlatter.container = nav;
      } else {
        navPlatter?.update();
      }
      for (const [group, platter] of segmentPlatters) {
        if (group.isConnected) continue;
        platter.destroy();
        segmentPlatters.delete(group);
      }
      for (const group of ctx.root.querySelectorAll('.segmented')) {
        if (!segmentPlatters.has(group)) {
          segmentPlatters.set(group, attachPlatter(group, {
            orientation: 'horizontal',
            items: () => [...group.querySelectorAll('button')],
            selected: () => group.querySelector('[aria-checked="true"]'),
          }));
        } else {
          segmentPlatters.get(group).update();
        }
      }
    }
    ctx.onCleanup(() => {
      navPlatter?.destroy();
      for (const platter of segmentPlatters.values()) platter.destroy();
      segmentPlatters.clear();
    });

    function draw() {
      if (ctx.signal.aborted) return;
      ctx.render(html`<div class="page settings">
        <header class="page-header"><h1 class="page-title">Settings</h1></header>
        <div class="settings-layout">
          <nav class="settings-nav" aria-label="Settings sections" data-focus-zone="column" data-focus-zone-key="settings-nav"
              data-focus-memory="off" data-focus-down="none" data-focus-up="topbar">
            ${SECTIONS.map((section) => html`<button class="settings-nav-item" data-look="platter-item" data-section=${section.id}
                data-focus-key="settings:nav:${section.id}" ?data-focus-entry=${section.id === activeSection}
                aria-current=${section.id === activeSection ? 'true' : nothing}
                @click=${() => jump(section.id)}>${icon(section.icon)}<span>${section.label}</span></button>`)}
          </nav>
          <div class="settings-content">
            ${profileSection()}${playbackSection()}${interfaceSection()}${serverSection()}${updatesSection()}${aboutSection()}
          </div>
        </div>
      </div>`);
      platters();
    }

    async function loadServerPrefs() {
      state.serverError = null;
      draw();
      try {
        state.server = await api.get('/me/preferences', { signal: ctx.signal });
      } catch (error) {
        if (isAbortError(error)) return;
        state.serverError = error.message;
      }
      draw();
    }

    ctx.subscribe(session.state, () => draw());
    ctx.subscribe({ subscribe: (fn) => shell.prefs.subscribe(fn) }, () => draw());
    draw();

    shell.secureStorageMode().then((mode) => {
      state.storageMode = mode;
      draw();
    }, () => {});
    shell.updates.getState().then((update) => {
      state.update = update;
      draw();
    }, () => {});
    ctx.onCleanup(shell.on('update', (event) => {
      state.update = event?.update ?? state.update;
      draw();
    }));
    api.get('/me/sessions', { signal: ctx.signal }).then((result) => {
      state.sessions = result?.items ?? [];
      draw();
    }, (error) => {
      if (isAbortError(error)) return;
      state.sessions = [];
      draw();
    });
    await loadServerPrefs();
  },

  onKey(event, ctx) {
    return ctx.page?.key(event) ?? false;
  },
};
