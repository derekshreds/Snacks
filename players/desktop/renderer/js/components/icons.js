// Icon set: a 24-unit grid with 2 units of padding, round caps and joins, geometry on whole units where it
// can be. Strokes are non-scaling (components.css): their width is set in CSS px per
// size and density, so every icon lands on whole device pixels at DPR 1, 1.5 and 2. Transport glyphs are
// filled; the skip icons carry real numerals (SVG text in the system font), not stroked shapes.
// Usage: icon('play'), icon('check', { label: 'Watched' }), icon('play', { fill: true }).
// Icons are decorative (aria-hidden) unless a label is given.

import { html, svg, nothing } from '../core/render.js';

const PATHS = {
  home: svg`<path d="m3 10 9-7 9 7v10a1 1 0 0 1-1 1h-5v-7H9v7H4a1 1 0 0 1-1-1z"/>`,
  library: svg`<path d="M4.5 19.5v-15m4.5 15v-15"/><rect x="12" y="4.5" width="4" height="15" rx="1"/><path d="m18.2 5.4 2.9 13.6"/><path d="M3 20.5h18"/>`,
  search: svg`<circle cx="11" cy="11" r="7"/><path d="M16 16l5 5"/>`,
  bookmark: svg`<path d="M6 4h12v17l-6-4-6 4z"/>`,
  tv: svg`<rect x="2" y="4" width="20" height="13" rx="2"/><path d="M8 21h8M12 17v4"/>`,
  film: svg`<rect x="3" y="4" width="18" height="16" rx="2"/><path d="M7 4v16m10-16v16M3 9h4m-4 6h4m10-6h4m-4 6h4"/>`,
  music: svg`<path d="M9 18V5l11-2v13M9 9l11-2"/><ellipse cx="6" cy="18" rx="3" ry="2.5"/><ellipse cx="17" cy="16" rx="3" ry="2.5"/>`,
  settings: svg`<path d="M9.66 5.19 L9.92 2.22 L14.08 2.22 L14.34 5.19 L16.72 6.57 L19.43 5.31 L21.51 8.91 L19.07 10.63 L19.07 13.37 L21.51 15.09 L19.43 18.69 L16.72 17.43 L14.34 18.81 L14.08 21.78 L9.92 21.78 L9.66 18.81 L7.28 17.43 L4.57 18.69 L2.49 15.09 L4.93 13.37 L4.93 10.63 L2.49 8.91 L4.57 5.31 L7.28 6.57Z"/><circle cx="12" cy="12" r="3"/>`,
  'chevron-left': svg`<path d="M15 5l-7 7 7 7"/>`,
  'chevron-right': svg`<path d="M9 5l7 7-7 7"/>`,
  'chevron-down': svg`<path d="M5 9l7 7 7-7"/>`,
  'chevron-up': svg`<path d="M5 15l7-7 7 7"/>`,
  'arrow-right': svg`<path d="M4 12h16m-6-6 6 6-6 6"/>`,
  'arrow-left': svg`<path d="M20 12H4m6-6-6 6 6 6"/>`,
  play: svg`<path d="M8 5.27v13.46a1 1 0 0 0 1.52.85l11.05-6.73a1 1 0 0 0 0-1.7L9.52 4.42A1 1 0 0 0 8 5.27z"/>`,
  pause: svg`<rect x="6" y="4" width="4" height="16" rx="1.5"/><rect x="14" y="4" width="4" height="16" rx="1.5"/>`,
  info: svg`<circle cx="12" cy="12" r="9"/><path d="M12 11v6"/><circle class="icon-solid" cx="12" cy="7.5" r="1.25"/>`,
  close: svg`<path d="m6 6 12 12M18 6 6 18"/>`,
  plus: svg`<path d="M12 5v14M5 12h14"/>`,
  minus: svg`<path d="M5 12h14"/>`,
  check: svg`<path d="M5 12l5 5L19 7"/>`,
  'check-circle': svg`<circle cx="12" cy="12" r="9"/><path d="m8 12.3 2.7 2.7L16 9.5"/>`,
  // Watched (on): the same mark as a solid disc with the check knocked out in the colour behind it.
  'check-circle-solid': svg`<circle class="icon-solid" cx="12" cy="12" r="9.5"/><path class="icon-knockout" d="m8 12.3 2.7 2.7L16 9.5"/>`,
  link: svg`<path d="m9 15 6-6m-5-3 2-2a5 5 0 0 1 7 7l-2 2M7 11l-2 2a5 5 0 0 0 7 7l2-2"/>`,
  shield: svg`<path d="m12 3 8 3v5c0 5-4 8-8 10-4-2-8-5-8-10V6z"/><path d="m8 12 3 3 5-6"/>`,
  lock: svg`<rect x="4.5" y="10.5" width="15" height="10" rx="2"/><path d="M8 10.5V7.5a4 4 0 0 1 8 0v3"/>`,
  expand: svg`<path d="M4 9V4h5M15 4h5v5M20 15v5h-5M9 20H4v-5"/>`,
  shrink: svg`<path d="M9 4v5H4M20 9h-5V4M15 20v-5h5M4 15h5v5"/>`,
  volume: svg`<path d="M4 9h4l5-4v14l-5-4H4z"/><path d="M16 9a4 4 0 0 1 0 6M19 6a8 8 0 0 1 0 12"/>`,
  muted: svg`<path d="M4 9h4l5-4v14l-5-4H4z"/><path d="M16 9l5 6M21 9l-5 6"/>`,
  'back-ten': svg`<path d="M12 5a8 8 0 1 1-8 8"/><path d="M12 2L9 5l3 3"/><text class="icon-num" x="12" y="13">10</text>`,
  'forward-ten': svg`<path d="M12 5a8 8 0 1 0 8 8"/><path d="M12 2l3 3-3 3"/><text class="icon-num" x="12" y="13">10</text>`,
  alert: svg`<path d="m12 3.5 9.5 16.5h-19z"/><path d="M12 10v4.5m0 3v.1"/>`,
  previous: svg`<rect x="4" y="5" width="2.5" height="14" rx="1"/><path d="M20 5.83v12.34a1 1 0 0 1-1.55.83l-9.25-6.17a1 1 0 0 1 0-1.66l9.25-6.17A1 1 0 0 1 20 5.83z"/>`,
  next: svg`<rect x="17.5" y="5" width="2.5" height="14" rx="1"/><path d="M4 5.83v12.34a1 1 0 0 0 1.55.83l9.25-6.17a1 1 0 0 0 0-1.66L5.55 5a1 1 0 0 0-1.55.83z"/>`,
  shuffle: svg`<path d="M3 6h3c5 0 7 12 12 12h3m-4-4 4 4-4 4M3 18h3c2 0 3-2 5-5m2-4c2-3 3-3 5-3h3m-4-4 4 4-4 4"/>`,
  repeat: svg`<path d="m17 2 4 4-4 4M3 11V9a3 3 0 0 1 3-3h15M7 22l-4-4 4-4m14-1v2a3 3 0 0 1-3 3H3"/>`,
  'repeat-one': svg`<path d="m17 2 4 4-4 4M3 11V9a3 3 0 0 1 3-3h15M7 22l-4-4 4-4m14-1v2a3 3 0 0 1-3 3H3m8-9 1-1v5"/>`,
  queue: svg`<path d="M3 5h17M3 10h17M3 15h9m4-1 5 3-5 3z"/>`,
  spark: svg`<path d="m12 2 2.7 7.3L22 12l-7.3 2.7L12 22l-2.7-7.3L2 12l7.3-2.7z"/>`,
  user: svg`<circle cx="12" cy="8" r="4"/><path d="M4 21a8 8 0 0 1 16 0"/>`,
  users: svg`<circle cx="9" cy="8" r="3.5"/><path d="M2.5 20a6.5 6.5 0 0 1 13 0"/><path d="M16 4.6a3.5 3.5 0 0 1 0 6.8M18 14a6.5 6.5 0 0 1 3.5 6"/>`,
  'sign-out': svg`<path d="M15 4h3a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2h-3"/><path d="m10 8-4 4 4 4M6 12h10"/>`,
  server: svg`<rect x="3" y="4" width="18" height="7" rx="2"/><rect x="3" y="13" width="18" height="7" rx="2"/><path d="M7 7.5h.01M7 16.5h.01"/>`,
  wifi: svg`<path d="M2 8.8a15 15 0 0 1 20 0M5 12.6a10 10 0 0 1 14 0M8.5 16.4a5 5 0 0 1 7 0M12 20h.01"/>`,
  'wifi-off': svg`<path d="m2 2 20 20M8.5 16.4a5 5 0 0 1 7 0M5 12.6a10 10 0 0 1 4-2.4m6 0a10 10 0 0 1 4 2.4M2 8.8a15 15 0 0 1 4.4-2.9m4.4-1a15 15 0 0 1 11.2 3.9M12 20h.01"/>`,
  refresh: svg`<path d="M20 11a8 8 0 0 0-14.6-4.5L4 8"/><path d="M4 3v5h5M4 13a8 8 0 0 0 14.6 4.5L20 16"/><path d="M20 21v-5h-5"/>`,
  trash: svg`<path d="M4 7h16M10 11v6m4-6v6M6 7l1 13h10l1-13M9 7V4h6v3"/>`,
  backspace: svg`<path d="M21 5H9l-6 7 6 7h12z"/><path d="m12 9 6 6m0-6-6 6"/>`,
  keyboard: svg`<rect x="2" y="5" width="20" height="14" rx="2"/><path d="M6 9h.01M10 9h.01M14 9h.01M18 9h.01M6 13h.01M18 13h.01M10 13h4M7 16h10"/>`,
  sliders: svg`<path d="M4 7h9M17 7h3M4 12h3M11 12h9M4 17h11M19 17h1"/><circle cx="15" cy="7" r="2"/><circle cx="9" cy="12" r="2"/><circle cx="17" cy="17" r="2"/>`,
  captions: svg`<rect x="2" y="5" width="20" height="14" rx="3"/><path d="M10.5 10H9a1.5 1.5 0 0 0-1.5 1.5v1A1.5 1.5 0 0 0 9 14h1.5M17 10h-1.5a1.5 1.5 0 0 0-1.5 1.5v1a1.5 1.5 0 0 0 1.5 1.5H17"/>`,
  audio: svg`<path d="M4 10v4m4-7v10m4-13v16m4-13v10m4-7v4"/>`,
  pip: svg`<rect x="2" y="4" width="20" height="16" rx="2"/><rect class="icon-solid" x="12" y="11" width="7" height="6" rx="1"/>`,
  speed: svg`<path d="M12 21a9 9 0 1 1 9-9"/><path d="m12 12 4.5-4.5M21 16v5h-5"/>`,
  stats: svg`<path d="M4 20V10m6 10V4m6 16v-7m4 7H2"/>`,
  eye: svg`<path d="M2 12s3.6-7 10-7 10 7 10 7-3.6 7-10 7S2 12 2 12z"/><circle cx="12" cy="12" r="3"/>`,
  'eye-off': svg`<path d="m3 3 18 18M10.6 5.1A10 10 0 0 1 12 5c6.4 0 10 7 10 7a17 17 0 0 1-3.2 4M6.6 6.6A17 17 0 0 0 2 12s3.6 7 10 7a10 10 0 0 0 5.4-1.6M9.9 9.9a3 3 0 0 0 4.2 4.2"/>`,
  more: svg`<circle cx="5" cy="12" r="1.3"/><circle cx="12" cy="12" r="1.3"/><circle cx="19" cy="12" r="1.3"/>`,
  'more-vertical': svg`<circle cx="12" cy="5" r="1.3"/><circle cx="12" cy="12" r="1.3"/><circle cx="12" cy="19" r="1.3"/>`,
  star: svg`<path d="m12 3 2.8 5.8 6.2.9-4.5 4.4 1.1 6.2L12 17.4l-5.6 2.9 1.1-6.2L3 9.7l6.2-.9z"/>`,
  calendar: svg`<rect x="3" y="5" width="18" height="16" rx="2"/><path d="M3 10h18M8 3v4m8-4v4"/>`,
  clock: svg`<circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/>`,
  globe: svg`<circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3a14 14 0 0 1 0 18M12 3a14 14 0 0 0 0 18"/>`,
  external: svg`<path d="M14 4h6v6M20 4l-9 9M18 14v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1h5"/>`,
  sparkles: svg`<path d="M12 3v4m0 10v4M3 12h4m10 0h4M6 6l2 2m8 8 2 2M6 18l2-2m8-8 2-2"/>`,
  remove: svg`<circle cx="12" cy="12" r="9"/><path d="m9 9 6 6m0-6-6 6"/>`,
  history: svg`<path d="M3 12a9 9 0 1 0 3-6.7L3 8"/><path d="M3 3v5h5M12 7v5l3 2"/>`,
  devices: svg`<rect x="2" y="4" width="14" height="10" rx="1.5"/><path d="M6 18h6M9 14v4"/><rect x="17" y="8" width="5" height="12" rx="1"/>`,
};

// Glyphs that read better filled than stroked: the transport set and a few marks.
const FILLED = new Set(['play', 'pause', 'previous', 'next', 'star', 'more', 'more-vertical']);

/**
 * icon(name, { label, className, fill }) → <svg class="icon">.
 * Unknown names render the info glyph so a typo is visible but harmless.
 */
export function icon(name, { label, className = '', fill } = {}) {
  const filled = fill ?? FILLED.has(name);
  const classes = `icon${filled ? ' icon-fill' : ''}${className ? ` ${className}` : ''}`;
  return html`<svg class=${classes} viewBox="0 0 24 24" aria-hidden=${label ? 'false' : 'true'} role=${label ? 'img' : nothing}
    aria-label=${label ?? nothing} focusable="false">${PATHS[name] ?? PATHS.info}</svg>`;
}
