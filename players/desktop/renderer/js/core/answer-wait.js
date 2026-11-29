// How long a screen waits for a server answer the cached facts can stand in for. DOM-free.
//
// The boot's and a pick's PIN-less ask (POST /auth/token without the PIN — core/session.js boot, views/profiles.js) and Manage
// profiles → Remove's fresh read (GET /profiles — views/profiles-model.js) ride the shell's call timeouts when the server is silent:
// 15 s for the ask (electron/auth.cjs call()), 4 s for the read plus 4 s per re-list still in flight before it. The boot sat on an
// empty app shell for those 15 s (an earlier build showed its pad at once, from the cached label). A screen now waits at most
// ASK_WAIT_MS; then the cached label decides — a PIN profile gets its pad (fails closed) — and the answer still out is FOLLOWED
// when it lands (padOverPending): one request out for the profile while the ask is the user's (single flight: a pick joins the
// boot's ask) — a pick after the user LEFT the ask sends a new one (the left one's POST is spent) — a PIN the server no longer
// wants is never sent, and a pad nobody has typed into goes away when the answer says it is not needed.
//
// ASK_WAIT_MS: normal answers measured on the slow test Mac — the real server's POST /auth/token
// p99 48 / max 53 ms (n 68) and GET /profiles max 11 ms (n 65); in the app under an 8-process load, renderer → proxy → server
// p99 38 / max 141 ms (n 120) — so 1 s keeps a normal answer inside it ~7× over, and a silent server's first usable screen inside
// the 1–2 s start target. A slower answer is not lost: it is followed (above).

export const ASK_WAIT_MS = 1000;

/** `promise`'s outcome as a value — { ok: true, value } | { ok: false, error } — never a rejection. */
export function outcomeOf(promise) {
  return Promise.resolve(promise).then((value) => ({ ok: true, value }), (error) => ({ ok: false, error }));
}

/** The outcome (from outcomeOf) if it settles within `ms`, else null: still out. */
export function within(outcome, ms = ASK_WAIT_MS) {
  let timer = null;
  const late = new Promise((resolve) => { timer = setTimeout(() => resolve(null), ms); });
  return Promise.race([outcome, late]).finally(() => clearTimeout(timer));
}

/**
 * What a PIN-less ask's answer means for a pad opened while it was out: 'in' (the profile is in without its PIN — the ask was the
 * one mint), 'out' (no PIN can help: 403 `forbidden` — the device may no longer use the profile — or 401 `needs_auth` — its sign-in
 * ended; keyed on the error CODE, as every pad's way out), 'gone' (`superseded`: the user left the ask's flow — nothing of it
 * moves the screen, and a PIN typed on it is never sent), else 'pin' (pin_required, unreachable, 429…:
 * the PIN decides).
 */
export function askVerdict(outcome) {
  if (outcome?.ok) return 'in';
  const code = outcome?.error?.code;
  if (code === 'superseded') return 'gone';
  return code === 'forbidden' || code === 'needs_auth' ? 'out' : 'pin';
}

/**
 * A PIN pad the cached label opened while the answer that decides it is still out (`pending`: an outcome from outcomeOf).
 *   decide(outcome) → 'in' | 'out' | 'gone' | 'pin' (askVerdict for an ask; a removal's read says 'in' when no PIN is needed);
 *   send(pin)       the PIN's own request (only ever after the pending answer);
 *   admit(outcome)  what 'in' does when the PIN was typed (nothing for an ask — it is already in; the removal without a PIN).
 * → submit(pin) for the pad: waits for the pending answer first — 'in' → admit (nothing sent), 'out' → throws its error (the pad's
 *   `leave`), 'pin' → send(pin);
 *   follow({ dismiss, leave, close = dismiss }): the pad nobody typed into follows the same answer — 'in' → dismiss(), 'out' →
 *   leave(error) (its way out; true → close()), 'pin' → it stays. A pad being typed into is left to its submit (it waits for the
 *   same answer).
 */
export function padOverPending(pending, { decide, send, admit = () => undefined }) {
  let typing = false;
  let cancelled = false; // (cancel() — the pad closed, its submit dies with it)
  return {
    async submit(pin) {
      typing = true;
      try {
        const outcome = await pending;
        const verdict = decide(outcome);
        if (cancelled) throw Object.assign(new Error('Another choice was made meanwhile.'), { code: 'superseded' });
        if (verdict === 'in') return await admit(outcome);
        if (verdict === 'out') throw outcome.error;
        if (verdict === 'gone') throw outcome.error; // the pad's leave closes it quietly: nothing sent, nowhere to go
        return await send(pin);
      } finally {
        typing = false;
      }
    },
    follow({ dismiss, leave, close = dismiss }) {
      pending.then((outcome) => {
        if (typing) return;
        const verdict = decide(outcome);
        if (verdict === 'in') dismiss();
        else if (verdict === 'out' && leave(outcome.error) === true) close();
      });
    },
    /** The pad over the pending answer was closed without a PIN: a submit still waiting on that answer then sends nothing — no
     *  admit, no PIN (its key's `superseded`), whatever the answer. */
    cancel() {
      cancelled = true;
    },
  };
}

/**
 * A renewal's PIN-less mint (main.js renewAccess → shell.reauthenticate) for a profile the cached label says HAS a PIN, bounded as a
 * pick's ask is (unbounded, it waited for the shell call's 15 s on a silent server under a PIN hold that shows nothing — a frozen
 * frame, no ring, no pad; an earlier build opened the pad at once from the label). `answer`: reauthenticate's promise.
 * Unanswered at `ms` (ASK_WAIT_MS) and `still()` this renewal's → open(held): the pad over the mint still out (padOverPending,
 * the same late-answer rules as the boot's and a pick's pad: its PIN waits for the answer; untouched, in → dismissed, out → its
 * way out, pin → it stays). Answered in time → nothing here (the shell's auth-required
 * brings the pad, or the renewal is in). → the held pad, or null.
 * The answer as askVerdict reads it (renewalOutcome): { ok: true } in; { ok: false } — the shell said auth-required, and its state,
 * updated before it answered, says why: the sign-in forgotten (a 401) needs_auth, the profile no longer listed forbidden, else the
 * PIN is wanted (403 pin_required); a rejection (no answer, 429, 5xx) is kept as it is — the PIN decides (fails closed).
 */
export function renewalOutcome(answer, key, readState) {
  return outcomeOf(Promise.resolve(answer).then(async (value) => {
    if (value?.ok) return value;
    const state = await Promise.resolve().then(readState).catch(() => null);
    const listed = state?.profiles?.find((profile) => profile.key === key);
    const code = !state ? 'pin_required' : !listed ? 'forbidden' : listed.remembered === false ? 'needs_auth' : 'pin_required';
    throw Object.assign(new Error('Enter the PIN for this profile.'), { code });
  }));
}

export async function padOverRenewal(answer, { key, readState, send, open, still = () => true, ms = ASK_WAIT_MS }) {
  if (await within(outcomeOf(answer), ms)) return null;
  if (!still()) return null;
  const held = padOverPending(renewalOutcome(answer, key, readState), { decide: askVerdict, send });
  open(held);
  return held;
}
