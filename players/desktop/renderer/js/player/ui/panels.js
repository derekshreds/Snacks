// Player panels: Audio & Subtitles, Quality, Speed. Each is an opaque e3 popover above its button whose
// lists wrap (the menu zones: player-panel:<id>, column, data-focus-wrap).
// `get()` returns the controller's current state; panels re-render in place after a choice so the
// check marks move without closing (two-column Audio & Subtitles), or close (single lists).

import { html } from '../../core/render.js';
import { channelLayout, languageName, formatBitrate } from '../../core/format.js';
import { openPlayerPopover, optionRow } from './popover.js';
import { qualityMenu } from '../quality.js';

export const SPEEDS = [0.5, 0.75, 1, 1.25, 1.5, 2];

/** Codec and channel layout, minus whatever the server's label already says ("English · EAC3 5.1"). */
function audioHint(track) {
  const label = String(track.label ?? '').toLowerCase();
  return [track.codec ? track.codec.toUpperCase() : null, channelLayout(track.channels)]
    .filter((part) => part && !label.includes(part.toLowerCase()))
    .join(' · ') || null;
}

function subtitleLabel(track) {
  const base = track.label || languageName(track.language);
  return track.forced && !/forced/i.test(base) ? `${base} (Forced)` : base;
}

/** Audio & Subtitles: two columns, choices apply immediately and the panel stays open. */
export function openTracksPanel({ container, anchor, get, onAudio, onSubtitle, onClose }) {
  const panel = openPlayerPopover({
    container,
    anchor,
    label: 'Audio and subtitles',
    className: 'player-popover--tracks',
    onClose,
    render: () => {
      const s = get();
      const audio = s.session?.audioTracks ?? [];
      const subtitles = s.session?.subtitleTracks ?? [];
      return html`
        <div class="player-panel-columns">
          <section class="player-panel-column" aria-label="Audio">
            <h3 class="player-panel-heading">Audio</h3>
            <div class="player-panel-list" role="menu" data-focus-zone="column" data-focus-zone-key="player-panel:audio" data-focus-wrap>
              ${audio.length ? audio.map((track) => optionRow({
                key: `audio-${track.index}`,
                label: track.label || languageName(track.language),
                hint: audioHint(track),
                checked: track.index === s.audioIndex,
                onSelect: () => {
                  onAudio(track.index);
                  panel.update();
                },
              })) : html`<p class="player-panel-empty">Default</p>`}
            </div>
          </section>
          <section class="player-panel-column" aria-label="Subtitles">
            <h3 class="player-panel-heading">Subtitles</h3>
            <div class="player-panel-list" role="menu" data-focus-zone="column" data-focus-zone-key="player-panel:subtitles" data-focus-wrap>
              ${optionRow({ key: 'sub-off', label: 'Off', checked: !s.subtitle, onSelect: () => { onSubtitle(null); panel.update(); } })}
              ${subtitles.map((track) => optionRow({
                key: `sub-${track.id}`,
                label: subtitleLabel(track),
                hint: track.imageBased ? 'Burned in' : null,
                checked: s.subtitle?.id === track.id,
                onSelect: () => {
                  onSubtitle(track.id);
                  panel.update();
                },
              }))}
            </div>
          </section>
        </div>`;
    },
  });
  return panel;
}

/**
 * Quality: Auto (current rung) / Original / the session's rungs (client-side locks) / lower rungs the
 * server can still make (PATCH). Rows come from quality.js qualityMenu(); the list scrolls for long
 * ladders. Closes after a choice.
 */
export function openQualityPanel({ container, anchor, get, onSelect, onClose }) {
  const panel = openPlayerPopover({
    container,
    anchor,
    label: 'Quality',
    className: 'player-popover--list',
    onClose,
    render: () => {
      const s = get();
      const rows = qualityMenu({ session: s.session, item: s.item, levels: s.levels, quality: s.quality, playing: s.quality.playing, removed: s.removedRungs });
      const choose = (action) => {
        panel.close();
        if (action) onSelect(action);
      };
      return html`
        <h3 class="player-panel-heading">Quality</h3>
        <div class="player-panel-list" role="menu" data-focus-zone="column" data-focus-zone-key="player-panel:quality" data-focus-wrap>
          ${rows.map((row) => optionRow({
            key: row.key,
            label: row.label,
            hint: row.hint ?? (formatBitrate(row.bitrate) || null),
            checked: row.checked,
            onSelect: () => choose(row.action),
          }))}
        </div>`;
    },
  });
  return panel;
}

/** Playback speed. Closes after a choice. */
export function openSpeedPanel({ container, anchor, get, onSelect, onClose }) {
  const panel = openPlayerPopover({
    container,
    anchor,
    label: 'Playback speed',
    className: 'player-popover--list player-popover--narrow',
    onClose,
    render: () => {
      const s = get();
      return html`
        <h3 class="player-panel-heading">Speed</h3>
        <div class="player-panel-list" role="menu" data-focus-zone="column" data-focus-zone-key="player-panel:speed" data-focus-wrap>
          ${SPEEDS.map((rate) => optionRow({
            key: `speed-${rate}`,
            label: rate === 1 ? 'Normal' : `${rate}×`,
            checked: s.rate === rate,
            onSelect: () => {
              panel.close();
              onSelect(rate);
            },
          }))}
        </div>`;
    },
  });
  return panel;
}
