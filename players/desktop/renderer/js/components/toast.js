// Toasts: transient messages in the topmost layer (above sheets and the player), offset above
// the music dock. The layer is an aria-live region, so messages are announced. A toast never takes
// focus by itself: it is announced, not focused, and the keys stay where they were. A toast with an action (Retry)
// is reachable by every input: Tab, and for a remote or gamepad a vertical move with
// nothing that way (Down past the last row, Up past the top bar; core/focus.js onMoveEdge) enters it as a one-item key
// layer: a fresh press only, never a held arrow's auto-repeat (so a held arrow never lands in it). Back leaves it (focus goes back
// where it was), OK activates; the notice stays while its action holds focus.
//
//   toast('Added to My List', { kind: 'success' })
//   toast("Couldn't save", { kind: 'error', action: { label: 'Retry', onSelect: retry } })
//   const t = toast('Preparing…', { duration: 0 }); t.dismiss();
//   Same `id` replaces an existing toast instead of stacking.
//
// Motion: a toast rises 12 px and fades in (200 ms) and fades out where it is (160 ms). The stack is
// placed by transform only (components/toast-model.js stackOffsets → --toast-y, CSS in views/onboarding.css): when
// one arrives or leaves, the others slide to their new places instead of jumping, and nothing shifts in layout.
// Reduced motion: everything is instant.

import { html, nothing, render, repeat } from '../core/render.js';
import { reducedMotion } from '../core/motion.js';
import { keys, PRIORITY } from '../core/keys.js';
import { focusElement, onMoveEdge } from '../core/focus.js';
import { icon } from './icons.js';
import { MAX_VISIBLE, AFTER_FOCUS_MS, actionTarget, durationFor, overflow, reachDirection, stackOffsets } from './toast-model.js';

const KIND_ICON = { success: 'check-circle', error: 'alert', info: 'info', warning: 'alert' };
const LEAVE_MS = 180; // the 160 ms fade-out and a frame; then the toast leaves the stack (the others slide down)

let toasts = [];
let sequence = 0;
let layer = null; // the key layer while a toast's action holds focus
let offEdge = null; // the focus engine's edge hook, while an actionable toast is up

function host() {
  return document.getElementById('layer-toast');
}

/** Lifts each toast above the ones after it (newest at the bottom). One read pass, then one write pass. */
function place(target) {
  const stack = target.querySelector('.toast-stack');
  if (!stack) return;
  const items = [...stack.children].filter((element) => element.classList.contains('toast'));
  const gap = parseFloat(getComputedStyle(stack).rowGap) || 0;
  const offsets = stackOffsets(items.map((element) => element.offsetHeight), gap);
  items.forEach((element, index) => element.style.setProperty('--toast-y', `${offsets[index]}px`));
}

function draw() {
  const target = host();
  if (!target) return;
  render(toasts.length ? html`<div class="toast-stack" data-focus-zone="row" data-focus-zone-key="toast" data-focus-memory="off">${repeat(toasts, (entry) => entry.id, (entry) => html`
    <div class="toast toast--${entry.kind}" ?data-leaving=${entry.leaving} role=${entry.kind === 'error' ? 'alert' : 'status'}>
      ${icon(KIND_ICON[entry.kind] ?? 'info')}
      <span class="toast-message">${entry.message}</span>
      ${entry.action ? html`<button class="btn btn-secondary btn-sm" data-look="platter" data-focus-key="toast:${entry.id}" ?disabled=${entry.leaving} @click=${() => {
        dismiss(entry.id);
        entry.action.onSelect?.();
      }}>${entry.action.label}</button>` : nothing}
    </div>`)}</div>` : nothing, target);
  place(target);
  syncReach();
}

/** Keeps the edge hook while an actionable toast is up; leaves the toast layer once none is. */
function syncReach() {
  const id = actionTarget(toasts);
  if (id && !offEdge) offEdge = onMoveEdge((direction, _active, info) => !layer && reachDirection(direction, info) && enter());
  if (!id) {
    offEdge?.();
    offEdge = null;
    leave();
  }
}

/** A remote / keyboard move reached the notice: its action takes focus inside a one-item key layer. */
function enter() {
  const id = actionTarget(toasts);
  const button = id ? host()?.querySelector(`[data-focus-key="toast:${CSS.escape(id)}"]`) : null;
  if (!button) return false;
  layer = keys.pushLayer({
    name: 'toast',
    priority: PRIORITY.TOAST,
    element: host(),
    onBack: () => {
      leave();
      return true;
    },
  });
  // The notice stays while its action holds focus.
  for (const entry of toasts) clearTimeout(entry.timer);
  if (!focusElement(button, { reveal: false, source: 'key' })) {
    leave();
    return false;
  }
  return true;
}

/** Focus leaves the notice (Back, its action, or the notice going): back to where it was; the timers run again. */
function leave() {
  if (!layer) return;
  const handle = layer;
  layer = null;
  handle.pop();
  for (const entry of toasts) {
    if (entry.leaving || !entry.action) continue;
    clearTimeout(entry.timer);
    entry.timer = setTimeout(() => dismiss(entry.id), AFTER_FOCUS_MS);
  }
}

function dismiss(id) {
  const entry = toasts.find((candidate) => candidate.id === id);
  if (!entry || entry.leaving) return;
  clearTimeout(entry.timer);
  entry.leaving = true;
  draw();
  setTimeout(() => {
    if (!entry.leaving) return; // shown again with the same id while it was fading out
    toasts = toasts.filter((candidate) => candidate !== entry);
    draw();
  }, reducedMotion() ? 0 : LEAVE_MS);
}

export function toast(message, { kind = 'info', action = null, duration, id } = {}) {
  const key = id ?? `t${++sequence}`;
  const existing = toasts.find((entry) => entry.id === key);
  if (existing) clearTimeout(existing.timer);
  const entry = existing ?? { id: key };
  Object.assign(entry, { message, kind, action, leaving: false });
  if (!existing) toasts.push(entry);
  for (const extra of overflow(toasts, MAX_VISIBLE)) dismiss(extra);
  const ms = durationFor({ kind, action, duration });
  if (ms > 0) entry.timer = setTimeout(() => dismiss(key), ms);
  draw();
  return { id: key, dismiss: () => dismiss(key) };
}

/** Toast for a failed request, using the server's message when it has one. */
export function toastError(error, fallback = 'Something went wrong.') {
  if (error?.name === 'AbortError') return null;
  return toast(error?.message || fallback, { kind: 'error' });
}
