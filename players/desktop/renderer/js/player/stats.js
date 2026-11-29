// "Stats for nerds" overlay rows (key I). DOM-free formatting; the controller gathers a snapshot
// from the engine and the session once per second while the overlay is open.

import { formatBitrate, formatClock, channelLayout } from '../core/format.js';

const METHOD = { directPlay: 'Direct Play', directStream: 'Direct Stream', transcode: 'Transcode' };

/**
 * snapshot: {
 *   session, method, variant (session variant), auto (bool), levelCodecs, width, height, frameRate,
 *   bandwidth (bps), bufferAhead (s), bufferGoal (s, hls.js maxBufferLength), dropped, decoded, position,
 *   duration, rate, audio (track), subtitle (track|null), engine: 'hls.js 1.7.3' | 'native',
 *   producer: producers.js at(position) — { letter, count, since } | null
 * }
 * On a cluster (`transcode.nodes` lists the nodes that may encode this session when it started, as opaque labels) the
 * rows say which machine made the segment on screen: the API doesn't say which node that is, so machines are told apart
 * by their init (A, B, … in the order this session showed them, per rung) — "Machine B of 2 · since 1:24", and a machine
 * of the rung that has stopped making it says since when ("A not seen since 1:20"). A server that names the producer
 * of each segment (X-Snacks-Producer) gives the real name: "Made by · node-1a2b3c4d · since 1:24" (`local`
 * reads "This server"), with or without cluster nodes.
 * Returns [{ label, value }].
 */
/**
 * A `Server-Timing` header of a playback answer (the shell's proxy, for the start-time rows): { proxyMs, upstreamMs, server:
 * [{ name, durMs }] } — `proxy` (in the shell before the request went upstream), `upstream` (from then to the server's
 * headers), and the server's own entries after them (`create;dur=…` on a create). Unreadable parts are left out; never throws.
 */
export function parseServerTiming(header) {
  const out = { proxyMs: null, upstreamMs: null, server: [] };
  for (const part of String(header ?? '').split(',')) {
    const [rawName, ...params] = part.trim().split(';');
    const name = rawName?.trim();
    if (!name) continue;
    const dur = Number(params.map((p) => p.trim()).find((p) => p.startsWith('dur='))?.slice(4));
    if (!Number.isFinite(dur)) continue;
    if (name === 'proxy') out.proxyMs = dur;
    else if (name === 'upstream') out.upstreamMs = dur;
    else if (out.server.length < 8) out.server.push({ name, durMs: dur });
  }
  return out;
}

/** The "Session start" row of Playback info from the create's timing (session.js acquire): null without one. */
export function createRequestRow(timing) {
  if (!timing || !Number.isFinite(timing.totalMs)) return null;
  const parsed = parseServerTiming(timing.header);
  const round = (value) => (Number.isFinite(value) ? Math.round(value) : null);
  const total = round(timing.totalMs);
  return {
    kind: 'create',
    ttfbMs: total,
    upstreamMs: round(parsed.upstreamMs),
    appMs: Number.isFinite(parsed.upstreamMs) ? Math.max(0, total - Math.round(parsed.upstreamMs)) : round(parsed.proxyMs),
    transferMs: null,
    serverOwn: parsed.server,
  };
}

export function statsRows(snapshot) {
  const s = snapshot ?? {};
  const session = s.session ?? {};
  const rows = [];
  const add = (label, value) => {
    if (value !== null && value !== undefined && value !== '') rows.push({ label, value: String(value) });
  };
  const method = METHOD[s.method ?? session.method] ?? s.method ?? '—';
  add('Playback', session.transcode?.reason ? `${method} · ${session.transcode.reason}` : method);
  add('Engine', s.engine);
  add('Session', session.sessionId ? `${session.sessionId.slice(0, 14)}…` : null);
  if (s.width && s.height) add('Video', `${s.width}×${s.height}${s.levelCodecs ? ` · ${s.levelCodecs}` : ''}`);
  if (s.variant) {
    const bits = formatBitrate(s.variant.bitrate);
    add('Quality', `${s.variant.label}${bits ? ` · ${bits}` : ''}${s.auto ? ' · Auto' : ' · Locked'}`);
  }
  if (s.audio) {
    const label = String(s.audio.label ?? '');
    const extra = [s.audio.codec?.toUpperCase(), channelLayout(s.audio.channels)]
      .filter((part) => part && !label.toLowerCase().includes(part.toLowerCase()));
    add('Audio', [label, ...extra].filter(Boolean).join(' · '));
  }
  add('Subtitles', s.subtitle ? `${s.subtitle.label}${s.subtitle.imageBased ? ' (burned in)' : ''}` : 'Off');
  add('Bandwidth', s.bandwidth ? formatBitrate(s.bandwidth) : null);
  const goal = Number(s.bufferGoal);
  add('Buffer', Number.isFinite(s.bufferAhead) ? `${s.bufferAhead.toFixed(1)} s ahead${goal > 0 ? ` · goal ${Math.round(goal)} s` : ''}` : null);
  if (Number.isFinite(s.decoded) && s.decoded > 0) add('Dropped frames', `${s.dropped ?? 0} of ${s.decoded}`);
  if (Number.isFinite(s.position)) add('Position', `${formatClock(s.position)} / ${formatClock(s.duration)}`);
  if (s.rate && s.rate !== 1) add('Speed', `${s.rate}×`);
  const nodes = session.transcode?.nodes;
  const producer = s.producer;
  // The server's own name for the producer (X-Snacks-Producer): `local` is this server, `node-…` a node.
  const called = (name) => (name === 'local' ? 'This server' : name);
  if (producer?.name) {
    const gone = (producer.others ?? []).filter((other) => other.lastSeen < producer.since - 0.05)
      .map((other) => `${other.name ? called(other.name) : `Machine ${other.letter}`} not seen since ${formatClock(other.lastSeen)}`);
    if (Array.isArray(nodes) && nodes.length) add('Machines', `${nodes.map((node) => (typeof node === 'string' ? node : node?.name ?? node?.id)).filter(Boolean).join(', ')} (at start)`);
    add('Made by', [called(producer.name), `since ${formatClock(producer.since)}`, ...gone].join(' · '));
  } else if (Array.isArray(nodes) && nodes.length) {
    add('Machines', `${nodes.map((node) => (typeof node === 'string' ? node : node?.name ?? node?.id)).filter(Boolean).join(', ')} (at start)`);
    if (producer?.letter) {
      const gone = (producer.others ?? []).filter((other) => other.lastSeen < producer.since - 0.05)
        .map((other) => `${other.letter} not seen since ${formatClock(other.lastSeen)}`);
      add('Made by', [`Machine ${producer.letter} of ${producer.count}`, `since ${formatClock(producer.since)}`, ...gone].join(' · '));
    }
  } else if (session.method === 'transcode') add('Encoding on', 'This server');
  // Where each kind of request's time went, the latest one of each (the start-time rows): to its first byte — in the app
  // (the renderer to the shell and its proxy) and upstream (the connection, the network, the server) — then the transfer.
  // The server's own part (what the server says it spent itself — its `Server-Timing` entries, as `create;dur=` on a
  // create) splits "server" further: the rest of it is the connection and the network.
  const REQUEST_LABEL = { create: 'Session start', master: 'Master', videoPlaylist: 'Video playlist', audioPlaylist: 'Audio playlist', init: 'Video init', fragment: 'Video segment', audioInit: 'Audio init', audioFragment: 'Audio segment' };
  for (const kind of Object.keys(REQUEST_LABEL)) {
    const r = (s.requests ?? []).find((entry) => entry.kind === kind);
    if (!r || !Number.isFinite(r.ttfbMs)) continue;
    const own = (r.serverOwn ?? []).filter((entry) => Number.isFinite(entry.durMs)).map((entry) => `${entry.name} ${Math.round(entry.durMs)}`).join(', ');
    const split = Number.isFinite(r.upstreamMs) ? ` (app ${r.appMs} · server ${r.upstreamMs}${own ? `, its own: ${own}` : ''})` : '';
    // The session start is timed to its whole answer (session.js acquire: a small JSON), the others to their first byte.
    const lead = kind === 'create' ? `answered in ${r.ttfbMs} ms` : `first byte ${r.ttfbMs} ms`;
    add(REQUEST_LABEL[kind], `${lead}${split}${Number.isFinite(r.transferMs) ? ` · transfer ${r.transferMs} ms` : ''}`);
  }
  return rows;
}
