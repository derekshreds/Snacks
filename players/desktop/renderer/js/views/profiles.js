// "Who's watching?" — household / remembered profiles from the shell (getState().profiles).
// Selecting a profile activates it through the shell (PIN pad for PIN profiles); "Add profile" signs
// in another account; "Manage" lets you forget profiles on this device.
//
// Look (profile tiles): a row of avatars that rest smaller and dimmer; the current one lifts and is lit
// from behind in the profile's own colour (--profile-color, onboarding.css), the light that follows it into its
// PIN pad. Focus: one row zone ("profiles") entered at the active profile; the actions row below.

import { html, nothing, repeat, vars } from '../core/render.js';
import { safeColor } from '../core/images.js';
import { session } from '../core/session.js';
import { avatar } from '../components/avatar.js';
import { icon } from '../components/icons.js';
import { openPinPad } from '../components/pin-pad.js'; // (the locked re-pick's pads only: unlockPick)
import { openAuthPad } from '../core/auth-pad.js';
import { confirmDialog } from '../components/sheet.js';
import { toast, toastError } from '../components/toast.js';
import { removeProfile } from './profiles-model.js';
import { ASK_WAIT_MS, within, outcomeOf, padOverPending, askVerdict, padOverRenewal, renewalOutcome } from '../core/answer-wait.js';
import { shell } from '../core/shell.js';
import { media } from '../core/media.js';

function hostOf(url) {
  try {
    return new URL(url).host;
  } catch {
    return url ?? '';
  }
}

export default {
  title: "Who's watching?",

  mount(ctx) {
    const state = { managing: false, busyKey: null };
    // The pick holding the picker busy now (its tile's spinner; every other press refused meanwhile, choose's first line) — else null
    // (a pending ask's UI must not outlive the ask). Its hold ends with its ask — answered, or LEFT (Manage opened, the pad over it
    // cancelled, another profile asked, the picker left: core/session.js abandonAsks resolves the ask's `over` at once) — and a pick
    // ends only its OWN hold: a left pick's late answer never clears a later hold (a Remove of the same tile sets the same key).
    // Before this, the busy key stood through Manage, so every tile, Remove included, refused until the shell call answered (≤ 15 s
    // on a silent server).
    let picking = null;
    const endPick = (pick) => {
      if (picking !== pick) return;
      picking = null;
      state.busyKey = null;
    };

    async function choose(profile) {
      // The user's latest action wins: a press on ANOTHER tile while a pick's ask is still out takes over — that ask is left
      // (core/session.js abandonAsks: its spinner goes at once, its late 200 dropped in the shell, its refusal routed nowhere) and its
      // hold ends; the new tile is chosen below. Still refused: a press on the pending tile itself (its spinner is the busy sign —
      // nothing asked twice), a pick whose answer is already in (`claimed`: the app is opening), and a Remove in flight (Manage's busy
      // key). Before this, every other tile was refused for as long as the ask was out (≤ the shell call's 15 s on a silent server).
      if (state.busyKey) {
        const left = picking && !state.managing && picking.key !== profile.key ? picking : null;
        const asked = left ? session.asking(left.key) : null; // (a locked profile's re-mint is its ask too)
        if (!left || !asked || asked.claimed) return;
        // (The left ask is left by session.ask below — the latest action wins: the new pick is registered FIRST, so a take-over is no
        // chain end. A press that asks nothing — the unlocked in-use tile (Home), a signed-out tile (its sign-in) — leaves it HERE, at
        // once, and ends its chain.)
        // The LOCKED in-use tile's re-pick DOES ask (session.unlock, after the lock is read again below): a take-over (the latest action
        // wins), never a chain end — the pending pick is left HERE, its activation dropped at once (a leave reaches the shell: its 200
        // landing during the re-read installs nothing), and its chain goes on into the re-pick's own ask.
        if (profile.remembered !== false && profile.key === session.current.activeProfileKey && session.current.locked === profile.key) session.leave(asked, { quiet: true });
        if (profile.key === session.current.activeProfileKey || profile.remembered === false) session.abandonAsks(left.key);
        endPick(left);
      }
      if (state.managing) {
        // A PIN profile (other than the unlocked active one) is removed only with its PIN (profiles-model.js) — whether it has
        // one is the server's answer, read beside the confirm sheet. Once Remove is confirmed the tile is busy until that answer is in
        // (the pad opens, or the profile goes): no second press meanwhile.
        let result = 'cancelled';
        // The busy sign is THIS Remove's own hold, from the confirm until its pad opens, the removal ends or the user leaves it; a hold
        // a later press set on the same tile — a second Remove, a pick — is never cleared by this one's late end.
        let holding = false;
        const settle = () => {
          if (!holding || state.busyKey !== profile.key) return;
          holding = false;
          state.busyKey = null;
          draw();
        };
        // The Remove's user entry is registered at the confirm's YES, so the confirm sheet, the read and the pad form ONE entry a later
        // action can LEAVE (a route change: main.js abandonAsks). Left, it removes nothing and opens nothing; on the no-PIN path
        // session.forget ends it UN-TAKEN (afterUser), the one chain-end path for every chain.
        let removal = null;
        let dismissedByRead = false; // (its pad dismissed by its own late read — the pad's close leaves the entry, and the removal goes on, as before)
        try {
          result = await removeProfile(profile, {
            current: () => session.current,
            confirm: async (target) => {
              const confirmed = await confirmDialog({
                title: `Remove ${target.displayName}?`,
                message: 'This device will forget the profile. Its watch history stays on the server, and you can add it again any time.',
                confirmLabel: 'Remove',
                destructive: true,
              });
              if (confirmed) {
                removal = session.intent('remove', target);
                state.busyKey = profile.key;
                holding = true;
                draw();
                // LEFT before its pad opens or the removal ends — Done, Manage again, a route change, a take-over — the hold goes WITH
                // the leave, the tile usable at once, as a pick's does: the entry's `over`.
                const entry = removal;
                void entry.over.then(() => { if (entry.abandoned) settle(); });
              }
              return confirmed;
            },
            readProfile: (key) => session.readProfile(key),
            // `dismissible`: the model is handed the pad's close, to dismiss a pad nobody typed into when the fresh read, still out
            // when the ask wait ended, lands and says no PIN is needed.
            askPin: (target, submit, leave, dismissible) => {
              settle();
              // The Remove pad is its own user-slot entry (one pad per entry, bound to it: the confirm's session.intent('remove')), opened
              // through auth-pad (the one pad opener, one layer) — the confirm's entry, never a second one (auth-pad refuses it once LEFT:
              // nothing drawn, nothing removed).
              const pad = openAuthPad(removal ?? session.intent('remove', target), { profile: target, prompt: 'Enter the PIN to remove this profile', submit, leave });
              if (!pad) return Promise.resolve(false); // (refused, the entry was left: nothing drawn, nothing removed)
              dismissible?.(() => { dismissedByRead = true; pad.close(); });
              return pad.closed;
            },
            // A Remove the user LEFT (its entry left before this call) removes nothing: `superseded`, shown nowhere.
            forget: (key, options) => (removal?.abandoned && !dismissedByRead
              ? Promise.reject(Object.assign(new Error('Another choice was made meanwhile.'), { code: 'superseded' }))
              : session.forget(key, options)),
          });
        } catch (error) {
          if (error?.code !== 'superseded') toastError(error);
        } finally {
          settle();
        }
        if (result === 'removed' || result === 'removed-signed-out') toast(`Removed ${profile.displayName} from this device`, { kind: 'success' });
        // The removal pad's PIN met a 401 (the sign-in ended): removed, then where a pick answered 401 goes — sign-in with the
        // device-end word (connect.js `reason=expired`; a pick's 401 lands the same — one string for one event).
        if (result === 'removed-signed-out') ctx.navigate('/connect', { query: { step: 'signin', reason: 'expired' } });
        return;
      }
      // Signed out on this device (or its sign-in expired): the shell has no token for it. `signIn`: its sign-in ended NOW (a 401) —
      // the device-end word, the one string for this event wherever the picker meets it (connect.js `reason=expired`; the removal's
      // 401 lands the same), its user name still filled in. `signInAgain`: a tile already signed out (no end now) — the lead
      // that names it.
      const signIn = () => ctx.navigate('/connect', { query: { step: 'signin', profile: profile.key, reason: 'expired' } });
      const signInAgain = () => ctx.navigate('/connect', { query: { step: 'signin', profile: profile.key } });
      // This device may no longer use the profile (403 forbidden — disabled, or out of the household): the shell read the device's
      // profiles again before answering, so the picker drawn from its state now no longer offers it (unless the server still lists
      // it: usable after all); a word on why, and the user stays on the picker.
      const unusable = () => {
        toast(`${profile.displayName} can’t be used on this device any more.`, { kind: 'info', id: 'auth' });
        return session.refresh().catch(() => {});
      };
      // A PIN pad whose answer says no PIN can help closes — a pad is never a dead end: the device's sign-in ended (401 → needs_auth)
      // → sign-in; the profile no longer usable here → the picker.
      const leave = (error) => {
        if (error?.code === 'superseded') return true; // the user left this pick: closed, nothing more
        if (error?.code === 'forbidden') {
          void unusable();
          return true;
        }
        if (error?.code !== 'needs_auth') return false;
        session.refresh().catch(() => {}).then(signIn);
        return true;
      };
      // A press whose continuation resumes after endAccess's DEVICE landing — a device end latched during the lock re-read below —
      // does nothing more: no ask, no landing, no word; endAccess's sign-in is the one landing. The re-read's own commit stays: a read,
      // not a landing.
      const latchAtPress = session.endLatch();
      // A lock the shell no longer backs — its access ended after the lock (a renewal's 403 that landed once its pad was cancelled) — is
      // read again at the re-pick (a lock means something only while the shell reports that profile active: core/session.js commit), so
      // the press is an ordinary pick, asked of the server — never a pad from that earlier answer.
      if (session.current.locked === profile.key) await session.refresh().catch(() => {});
      if (latchAtPress !== 'device' && session.endLatch() === 'device') return;
      if (profile.key === session.current.activeProfileKey) {
        // Locked (its access ended and its PIN pad was cancelled): the server decides whether its PIN is still wanted.
        if (session.current.locked === profile.key) {
          await unlockPick(profile, leave);
          return;
        }
        ctx.navigate('/home', { replace: true });
        return;
      }
      if (profile.remembered === false) {
        signInAgain();
        return;
      }
      // A profile labelled "PIN protected" is asked for without its PIN first, and its pad opens on the server's
      // `pin_required` below (when the pad opened from the label alone, a PIN an admin removed while the picker was shown — nothing
      // tells the device — kept its pad, and any digits unlocked it). A profile that has a PIN gets its pad one answer later (the
      // server refuses the PIN-less mint: no token is kept).
      state.busyKey = profile.key;
      const pick = { key: profile.key };
      picking = pick;
      draw();
      // The pick JOINS a PIN-less ask already out for this profile (the boot's, handed on — core/session.js ask): one POST
      // /auth/token. Its answer is waited for at most ASK_WAIT_MS (without that bound, a silent server kept the tile's spinner, and
      // every tile refused, for the shell call's 15 s; an earlier version opened the pad at once): a
      // profile the label says has a PIN then gets its pad now (fails closed), over the ask still out — its PIN waits for that
      // answer; untouched, it is dismissed if the answer lets the profile in (the app opens beneath it) and takes its way out on
      // forbidden / needs_auth (answer-wait.js padOverPending). A profile labelled without a PIN keeps its spinner until its answer
      // (the ask is its mint: ≤ the shell call's 15 s on a silent server) — the honest busy sign — and the rest of the picker stays
      // usable: a press on another tile takes over (the latest action wins, above); Back, Manage profiles and Change server leave the pick.
      const asking = session.ask(profile.key, profile);
      // The wait runs from the ask's SEND: with a film open the switch save goes first (core/session.js SWITCH_SAVE_MS, ≤ 1 s; the
      // tile busy meanwhile), so no pad can come before its ask does.
      const askEntry = session.asking(profile.key);
      // Left before it settles (Manage, …): the hold goes WITH the abandonment, the tile free at once.
      askEntry?.over?.then(() => {
        if (!askEntry.abandoned || picking !== pick) return;
        endPick(pick);
        if (!ctx.signal.aborted) draw();
      });
      await askEntry?.sent;
      if (profile.hasPin && !(await within(outcomeOf(asking), ASK_WAIT_MS))) {
        // The user left this pick meanwhile (Back, Change server, Manage): no pad over wherever they are now.
        if (askEntry?.abandoned) {
          endPick(pick);
          if (!ctx.signal.aborted) draw();
          return;
        }
        const held = padOverPending(outcomeOf(asking), { decide: askVerdict, send: (pin) => session.activate(profile.key, pin) });
        const pad = openAuthPad(askEntry, { profile, leave, submit: held.submit, held });
        if (pad) held.follow({ dismiss: pad.close, close: pad.close, leave });
        // Cancelled (Back, Escape): the user left this pick — auth-pad leaves its entry on close (its answer, still out, moves nothing
        // when it lands; its held submit dies with the pad); a pick of the tile again asks anew.
        endPick(pick);
        if (!ctx.signal.aborted) draw();
        return;
      }
      try {
        await asking;
      } catch (error) {
        // The user left this pick before its answer landed: nothing of it is shown — no pad, no word, no
        // sign-in over wherever they are now (the shell keeps the server's facts: a forgotten sign-in, a re-list).
        if (error?.code === 'superseded') return;
        if (error?.code === 'pin_required') {
          openAuthPad(askEntry, { profile, leave, submit: (pin) => session.activate(profile.key, pin) }); // (the pad stage: a pin_required answer keeps its entry)
        } else if (error?.code === 'forbidden') {
          await unusable();
        } else if (error?.code === 'needs_auth' || error?.code === 'unauthorized') {
          // ONE landing per END: when the 401 ended the profile IN USE too — its login: the shell lists it signed out — sign-in is
          // committed HERE, once (the discharge's quiet device end then commits nothing again, main.js endAccess); another login's
          // 401 leaves the profile in use, the sign-in form over the app as before.
          const inUse = session.current.phase === 'app' ? session.current.activeProfileKey : null;
          await session.refresh((facts) => (inUse && facts?.profiles?.some((candidate) => candidate.key === inUse && candidate.remembered === false) ? 'signin' : null)).catch(() => {});
          signIn();
        } else {
          toastError(error, `Couldn’t switch to ${profile.displayName}.`);
        }
      } finally {
        endPick(pick);
        if (!ctx.signal.aborted) draw();
      }
    }

    /**
     * The LOCKED active profile chosen again: asked of the server as the boot, a pick, a renewal and Remove are — never padded from
     * the lock (when it was padded from the lock, a PIN an admin removed meanwhile kept its pad, and any digits unlocked).
     * Its PIN-less RE-MINT (core/session.js unlock; ONE POST /auth/token — a PIN-less
     * activate of the profile already active would return its dead token): in → the app; refused (403 pin_required, no token) → its
     * pad here (the shell's auth-required is the lock's: main.js handleAuthRequired leaves a locked profile to this picker); a sign-in
     * ended → sign-in; taken off the device → the word. Bounded as a PIN-labelled pick is: unanswered at ASK_WAIT_MS, the label's pad
     * over the re-mint still out (padOverRenewal: its PIN waits for that answer; untouched, in → dismissed, out → its way out). The
     * tile busy meanwhile; another tile's press takes over (choose). At most one automatic POST per press; the PIN's own only if typed.
     */
    async function unlockPick(profile, leave) {
      state.busyKey = profile.key;
      const pick = { key: profile.key };
      picking = pick;
      draw();
      const still = () => picking === pick && !ctx.signal.aborted;
      const answer = session.unlock(profile.key);
      // The re-mint is the profile's ASK: LEFT — another tile taken over, Manage, the pad below cancelled, the picker left —
      // its hold ends at once and its late answer moves nothing (core/session.js relock).
      const run = session.asking(profile.key);
      run?.over?.then(() => {
        if (run.abandoned && picking === pick) endPick(pick);
        if (run.abandoned && !ctx.signal.aborted) draw();
      });
      const readState = () => shell.getState();
      const send = (pin) => session.activate(profile.key, pin);
      const padded = profile.hasPin ? await padOverRenewal(answer, {
        key: profile.key, readState, send, still,
        open: (held) => {
          const pad = openPinPad({ profile, leave, submit: held.submit });
          held.follow({ dismiss: pad.close, close: pad.close, leave });
          void pad.closed.then((unlocked) => unlocked || session.abandonAsks(profile.key)); // (cancelled: the unlock left)
        },
      }) : null;
      if (padded || !still()) {
        endPick(pick);
        if (!ctx.signal.aborted) draw();
        return;
      }
      const outcome = await renewalOutcome(answer, profile.key, readState);
      const mine = still(); // (another tile chosen meanwhile — even one already in: nothing of this re-mint is shown)
      endPick(pick);
      if (!ctx.signal.aborted) draw();
      if (!mine) return;
      const verdict = askVerdict(outcome);
      if (verdict === 'in') return; // the app (session.unlock committed it)
      if (verdict === 'out' && leave(outcome.error)) return;
      openPinPad({ profile, leave, submit: send });
    }

    // The boot's PIN-less ask handed on to this picker: its tile is busy while the ask is out, and
    // the picker draws again when it is over — answered, or LEFT (the boot pad cancelled, another profile asked: its spinner goes at
    // once, not when the shell call answers).
    const followed = new WeakSet();
    function tile(profile) {
      const live = session.asking(profile.key);
      const asking = live?.stage === 'pad' ? null : live; // (a kept entry's ask is answered and its pad is up: no spinner under it)
      if (asking && !followed.has(asking)) {
        followed.add(asking);
        (asking.over ?? asking.promise).then(draw, draw);
      }
      const busy = state.busyKey === profile.key || Boolean(asking);
      const active = profile.key === session.current.activeProfileKey;
      // "Watching now" only while this profile really has a video going here (playing or paused), never just for being
      // the profile in use.
      const watching = active && session.current.locked !== profile.key && media.active?.kind === 'video';
      return html`<li class="profile-tile">
        <button class="profile-button" data-look="lift" ${vars({ '--profile-color': safeColor(profile.avatar?.color) })}
            ?data-autofocus=${active} ?data-focus-entry=${active} aria-busy=${busy ? 'true' : 'false'}
            aria-label=${`${profile.displayName}${profile.hasPin ? ', PIN protected' : ''}${state.managing ? ', remove' : ''}`}
            data-focus-key=${`profile-${profile.key}`} @click=${() => choose(profile)}>
          <span class="profile-avatar">
            ${avatar(profile, { size: 'xl' })}
            ${busy ? html`<span class="profile-busy"><span class="spinner spinner-lg"></span></span>` : nothing}
            ${state.managing ? html`<span class="profile-remove">${icon('trash')}</span>` : nothing}
          </span>
          <span class="profile-name">${profile.displayName}</span>
          <span class="profile-meta">
            ${profile.remembered === false ? html`<span>Signed out</span>`
              : profile.hasPin ? html`<span class="profile-pin">${icon('lock')}<span>PIN</span></span>` : nothing}
            ${profile.restricted ? html`<span class="badge">Restricted</span>` : nothing}
            ${watching ? html`<span class="profile-current">Watching now</span>` : nothing}
          </span>
        </button>
      </li>`;
    }

    function draw() {
      if (ctx.signal.aborted) return;
      const { profiles, server } = session.current;
      // Read live: a lock while this picker is up moves the phase to 'profiles' without a remount.
      const switching = session.current.phase === 'app';
      ctx.render(html`<div class="onboard onboard--profiles">
        <div class="onboard-backdrop" aria-hidden="true"></div>
        <header class="onboard-brand"><img src="assets/snacks-mark.png" alt="" width="36" height="36"><span>snacks</span></header>
        <main class="profiles" ?data-managing=${state.managing}>
          <h1 class="profiles-title">${state.managing ? 'Manage profiles' : 'Who’s watching?'}</h1>
          <ul class="profiles-grid" data-focus-zone="row" data-focus-zone-key="profiles" data-focus-collection>
            ${repeat(profiles, (profile) => profile.key, tile)}
            ${state.managing ? nothing : html`<li class="profile-tile">
              <a class="profile-button profile-button--add" data-look="lift" href="#/connect?step=signin" data-focus-key="profile-add">
                <span class="profile-avatar"><span class="profile-add">${icon('plus')}</span></span>
                <span class="profile-name">Add profile</span>
                <span class="profile-meta">&nbsp;</span>
              </a>
            </li>`}
          </ul>
          <div class="profiles-actions" data-focus-zone="row">
            ${profiles.length ? html`<button class="btn ${state.managing ? 'btn-primary' : 'btn-secondary'}"
                @click=${() => { state.managing = !state.managing; if (state.managing) session.abandonAsks(); draw(); }}>${state.managing ? 'Done' : 'Manage profiles'}</button>` : nothing}
            ${switching && !state.managing ? html`<button class="btn btn-ghost" @click=${() => ctx.back()}>Cancel</button>` : nothing}
          </div>
        </main>
        <footer class="onboard-foot">
          ${icon('server')}<span>${server?.name ? `${server.name} · ` : ''}${hostOf(server?.url)}</span>
          <a class="link-quiet" data-look="link" href="#/connect">Change server</a>
        </footer>
      </div>`);
    }

    ctx.subscribe(session.state, () => draw());
    draw();
    // The server's list read again on every showing of the picker, never only the one saved at sign-in: a household profile created
    // (or made household) since shows. Its state is committed only while no pick or Remove is under way (session.readProfile's rule).
    shell.refreshProfiles().then(() => {
      if (!ctx.signal.aborted && !state.busyKey) session.refresh().catch(() => {});
    }, () => {});
  },

  onBack(ctx) {
    // Before a profile is active there's nowhere to go back to.
    if (session.current.phase !== 'app') return true;
    return false;
  },
};
