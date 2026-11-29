// The ONE opener of every auth pad: one pad at a time, bound to its entry. A PIN pad exists only as a LIVE registry entry's `pad`
// (core/session.js): the boot's, a pick's, the Remove's (the user slot) and the in-use profile's renewal / discharge (the renewal
// slot, opened only by main.js handleAuthRequired). The only importer of components/pin-pad.js (tests/renderer/hygiene.test.mjs) —
// except views/profiles.js, which keeps its import for unlockPick's two pads (a dated exception the hygiene test names).
//   Refusal: an entry that is not live gets null and NOTHING is drawn (no pad mounted only to be closed: no flash). Its own open pad
//       is returned (idempotent: one pad per entry). Another live entry's pad up → null, and the requester is LEFT — a user entry
//       ends its chain; a renewal-slot entry carries its PIN need into `owed`, its discharge opens the pad later.
//   Layer: one layer — #layer-modal at PRIORITY.MODAL (above the player and every dialog). The caller's submit runs under
//       `pad.submitting` (the binding the shell's take reads: a PIN mints only under the entry whose pad is submitting).
//   Close: unlocked → taken (the take has ended the entry); left, claimed, or ended by its own answer → nothing more;
//       otherwise the user cancelled it: leave(entry) FIRST, before the caller's continuation (`closed`) resumes — a user entry's chain
//       then ends (afterUser), and on a left renewal-slot entry handleAuthRequired runs its after-cancel step (lock the profile if
//       the shell still holds it, else refresh to the picker).
// `leave(error)` (the caller's way out: true = no PIN can help, the pad closes) ends the entry with that answer (`ending`), once.
// `held` (answer-wait.js padOverPending): the submit held on an answer still out — it dies with the pad (leave() cancels it).

import { openPinPad } from '../components/pin-pad.js';
import { PRIORITY } from './keys.js';
import { session } from './session.js';

export function openAuthPad(entry, { profile = entry?.profile ?? null, prompt, title, submit, leave = null, held = null } = {}) {
  if (!entry || !session.isCurrent(entry)) return null;
  if (entry.pad?.open) return entry.pad;
  entry.padAsked = true; // (a pad was asked for: a refused renewal-slot requester owes its PIN, never a renew)
  if (session.padOwner() && session.padOwner() !== entry) {
    session.leave(entry, { owe: entry.slot === 'renewal' });
    return null;
  }
  if (held) entry.held = held;
  const pad = { open: true, submitting: false, close: null, closed: null };
  const wrapped = async (pin) => {
    pad.submitting = true;
    try {
      return await submit(pin);
    } finally {
      pad.submitting = false;
    }
  };
  const ways = (error) => {
    const out = leave?.(error) === true;
    if (out && !entry.abandoned && !entry.ended) {
      entry.ending = true;
      session.conclude(entry, error);
    }
    return out;
  };
  const shown = openPinPad({
    profile, prompt, title, submit: wrapped, leave: ways,
    container: document.getElementById('layer-modal'),
    priority: PRIORITY.MODAL,
  });
  pad.close = () => shown.close();
  pad.closed = shown.closed.then((unlocked) => {
    pad.open = false;
    if (unlocked) session.conclude(entry, 'in');
    else if (!(entry.abandoned || entry.claimed || entry.ending || entry.ended)) session.leave(entry);
    return unlocked;
  });
  entry.pad = pad;
  return pad;
}
