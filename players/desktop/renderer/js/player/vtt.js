// WebVTT parser and cue lookup for the player's own subtitle overlay. DOM-free (unit-tested in node).
//
//   const cues = parseVtt(text);            // sorted by start; payloads parsed into a small safe AST
//   const index = createCueIndex(cues);
//   index.at(t) → cues active at time t (start <= t < end), in document order
//
// Supported: header/NOTE/STYLE/REGION blocks (skipped), optional cue identifiers, (hh:)mm:ss.ttt
// timestamps, cue settings line/position/align/size, payload tags <i> <b> <u> <c.x> <v Name>
// <lang xx> <ruby>/<rt>, inline timestamps (ignored) and the standard character references.
// The AST is rendered with lit-html, so a payload can never inject markup.

const TIMESTAMP = /^(?:(\d+):)?([0-5]\d):([0-5]\d)[.,](\d{1,3})$/;
const TIMING = /^(\S+)\s+-->\s+(\S+)(.*)$/;
const ENTITIES = { amp: '&', lt: '<', gt: '>', nbsp: ' ', lrm: '‎', rlm: '‏', quot: '"', apos: "'" };
const TAGS = new Set(['i', 'b', 'u', 'c', 'v', 'lang', 'ruby', 'rt']);

/** "01:02:03.500" → 3723.5; "02:03.5" → 123.5; null when malformed. */
export function parseTimestamp(value) {
  const match = TIMESTAMP.exec(String(value).trim());
  if (!match) return null;
  const [, hours = '0', minutes, seconds, fraction] = match;
  return Number(hours) * 3600 + Number(minutes) * 60 + Number(seconds) + Number(fraction.padEnd(3, '0')) / 1000;
}

function decodeEntities(text) {
  return text.replace(/&(#x[0-9a-f]+|#\d+|[a-z]+);/gi, (whole, name) => {
    if (name[0] === '#') {
      const code = name[1] === 'x' || name[1] === 'X' ? parseInt(name.slice(2), 16) : parseInt(name.slice(1), 10);
      return Number.isFinite(code) && code > 0 && code < 0x110000 ? String.fromCodePoint(code) : whole;
    }
    return ENTITIES[name.toLowerCase()] ?? whole;
  });
}

/**
 * Cue settings → { line, lineAlign, position, align, size } with numbers in percent where given.
 * `snap` is 'top' | 'bottom' | 'middle': where the overlay places the cue (we do not do full
 * WebVTT layout; this keeps signs and top-positioned cues out of the dialogue area).
 */
export function parseSettings(text) {
  const settings = { line: null, position: null, align: 'center', size: 100, snap: 'bottom' };
  for (const token of String(text || '').trim().split(/\s+/)) {
    const [key, raw] = token.split(':');
    if (!raw) continue;
    const value = raw.split(',')[0];
    if (key === 'align' && ['start', 'center', 'end', 'left', 'right', 'middle'].includes(value)) {
      settings.align = value === 'middle' ? 'center' : value === 'left' ? 'start' : value === 'right' ? 'end' : value;
    } else if (key === 'line') {
      if (value.endsWith('%')) {
        const percent = Number(value.slice(0, -1));
        if (Number.isFinite(percent)) settings.line = { percent };
      } else {
        const number = Number(value);
        if (Number.isFinite(number)) settings.line = { number };
      }
    } else if (key === 'position' && value.endsWith('%')) {
      const percent = Number(value.slice(0, -1));
      if (Number.isFinite(percent)) settings.position = percent;
    } else if (key === 'size' && value.endsWith('%')) {
      const percent = Number(value.slice(0, -1));
      if (Number.isFinite(percent) && percent > 0) settings.size = Math.min(100, percent);
    }
  }
  if (settings.line) {
    // Positive line numbers count from the top, negative ones from the bottom (-1 = last line).
    if ('percent' in settings.line) settings.snap = settings.line.percent < 40 ? 'top' : settings.line.percent < 60 ? 'middle' : 'bottom';
    else settings.snap = settings.line.number >= 0 ? 'top' : 'bottom';
  }
  return settings;
}

/**
 * Payload → AST: [{ type: 'text', value } | { type: 'br' } | { type: tag, classes, annotation, children }].
 * Unknown tags are dropped (their text is kept); unclosed tags close at the end of the payload.
 */
export function parsePayload(payload) {
  const root = { type: 'root', children: [] };
  const stack = [root];
  const top = () => stack[stack.length - 1];
  const pushText = (text) => {
    if (!text) return;
    const lines = decodeEntities(text).split('\n');
    lines.forEach((line, index) => {
      if (index > 0) top().children.push({ type: 'br' });
      if (line) top().children.push({ type: 'text', value: line });
    });
  };
  const pattern = /<([^>]*)>/g;
  let last = 0;
  let match;
  while ((match = pattern.exec(payload))) {
    pushText(payload.slice(last, match.index));
    last = pattern.lastIndex;
    const tag = match[1].trim();
    if (!tag || /^\d/.test(tag)) continue; // inline timestamp (karaoke): ignored
    if (tag[0] === '/') {
      const name = tag.slice(1).split(/[.\s]/)[0].toLowerCase();
      const index = stack.map((node) => node.type).lastIndexOf(name);
      if (index > 0) stack.length = index;
      continue;
    }
    const [head, ...rest] = tag.split(/\s+/);
    const [name, ...classes] = head.split('.');
    const type = name.toLowerCase();
    if (!TAGS.has(type)) continue;
    const node = { type, classes: classes.filter(Boolean), annotation: rest.join(' ') || null, children: [] };
    top().children.push(node);
    stack.push(node);
  }
  pushText(payload.slice(last));
  return root.children;
}

/** Plain text of an AST (tests, aria, stats). */
export function payloadText(nodes) {
  return nodes.map((node) => (node.type === 'text' ? node.value : node.type === 'br' ? '\n' : node.type === 'rt' ? '' : payloadText(node.children))).join('');
}

/**
 * Parses a WebVTT document. Returns cues sorted by start time:
 * [{ id, start, end, settings, nodes, text }]. Malformed blocks are skipped, never thrown.
 */
export function parseVtt(source) {
  const text = String(source ?? '').replace(/^﻿/, '').replace(/\r\n?/g, '\n');
  const blocks = text.split(/\n{2,}/);
  const cues = [];
  let order = 0;
  for (let b = 0; b < blocks.length; b += 1) {
    const lines = blocks[b].split('\n');
    while (lines.length && !lines[0].trim()) lines.shift();
    if (!lines.length) continue;
    if (b === 0 && lines[0].startsWith('WEBVTT')) {
      // The header block may continue with metadata lines; a cue can't share it.
      continue;
    }
    if (/^(NOTE|STYLE|REGION)(\s|$)/.test(lines[0])) continue;
    const timingIndex = lines.findIndex((line) => line.includes('-->'));
    if (timingIndex === -1 || timingIndex > 1) continue;
    const id = timingIndex === 1 ? lines[0].trim() : null;
    const timing = TIMING.exec(lines[timingIndex].trim());
    if (!timing) continue;
    const start = parseTimestamp(timing[1]);
    const end = parseTimestamp(timing[2]);
    if (start === null || end === null || end <= start) continue;
    const payload = lines.slice(timingIndex + 1).join('\n').replace(/\s+$/, '');
    if (!payload.trim()) continue;
    const nodes = parsePayload(payload);
    cues.push({ id, start, end, settings: parseSettings(timing[3]), nodes, text: payloadText(nodes), order: order++ });
  }
  cues.sort((a, b) => a.start - b.start || a.order - b.order);
  return cues;
}

/**
 * Fast lookup of the cues active at a time. Cues are sorted by start; a running maximum of end
 * times lets the backward scan stop as soon as no earlier cue can still be showing.
 */
export function createCueIndex(cues) {
  const list = cues ?? [];
  const maxEnd = new Float64Array(list.length);
  let running = -Infinity;
  for (let i = 0; i < list.length; i += 1) {
    running = Math.max(running, list[i].end);
    maxEnd[i] = running;
  }

  /** Index of the last cue with start <= t, or -1. */
  function lastStartingBefore(t) {
    let low = 0;
    let high = list.length - 1;
    let found = -1;
    while (low <= high) {
      const mid = (low + high) >> 1;
      if (list[mid].start <= t) {
        found = mid;
        low = mid + 1;
      } else {
        high = mid - 1;
      }
    }
    return found;
  }

  return {
    get size() {
      return list.length;
    },
    at(t) {
      if (!Number.isFinite(t)) return [];
      const active = [];
      for (let i = lastStartingBefore(t); i >= 0 && maxEnd[i] > t; i -= 1) {
        if (list[i].end > t) active.push(list[i]);
      }
      return active.sort((a, b) => a.order - b.order);
    },
  };
}

/** Stable key for a set of active cues (re-render only when it changes). */
export function cueSetKey(active) {
  return active.map((cue) => cue.order).join(',');
}
