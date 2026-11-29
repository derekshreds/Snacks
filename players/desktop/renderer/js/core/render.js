// Rendering: lit-html re-exports plus the component lifecycle helpers every view uses.
// (Imports lit-html, which touches `document` at load — keep this out of DOM-free modules.)
//
// Rules for templates:
//   - Never bind a `style` attribute (strict CSP blocks setAttribute('style'); lit's styleMap does that
//     on first render). Use the vars() element directive for CSS custom properties instead:
//       html`<div class="hero" ${vars({ '--ambient-bg': color, '--progress': 0.4 })}></div>`
//   - Lists use repeat(items, (item) => item.id, template) so DOM, focus and scroll survive updates. This repeat()
//     is lit's, with its reorders done by Element.moveBefore() (core/dom-move.js): a moved item keeps focus and its
//     running transitions/animations (lit's own moves remove and re-insert the nodes). litRepeat is the original.
//   - Stateful widgets extend Component (custom element, light DOM): they get an AbortSignal that
//     fires on disconnect, store subscriptions that end with them, and batched re-rendering.

import { html, svg, render, nothing, noChange } from '../../vendor/lit-html/lit-html.js';
import { directive, Directive, PartType } from '../../vendor/lit-html/directive.js';
import { repeat as litRepeat } from '../../vendor/lit-html/directives/repeat.js';
import { getDirectiveClass } from '../../vendor/lit-html/directive-helpers.js';
import { moveOrInsert } from './dom-move.js';
import { classMap } from '../../vendor/lit-html/directives/class-map.js';
import { ifDefined } from '../../vendor/lit-html/directives/if-defined.js';
import { live } from '../../vendor/lit-html/directives/live.js';
import { ref, createRef } from '../../vendor/lit-html/directives/ref.js';
import { keyed } from '../../vendor/lit-html/directives/keyed.js';
import { guard } from '../../vendor/lit-html/directives/guard.js';
import { when } from '../../vendor/lit-html/directives/when.js';
import { until } from '../../vendor/lit-html/directives/until.js';

export { html, svg, render, nothing, noChange, litRepeat, classMap, ifDefined, live, ref, createRef, keyed, guard, when, until };

// ---- repeat(): lit's keyed list, moving nodes with moveBefore() ---------------------------------------

const LitRepeatDirective = getDirectiveClass(litRepeat([], () => 0, () => nothing));
const nativeInsertBefore = globalThis.Node?.prototype.insertBefore;
function movingInsertBefore(node, ref) {
  return moveOrInsert(this, node, ref, nativeInsertBefore);
}

/**
 * lit's repeat() with state-preserving moves: while its keyed diff runs, the list's container inserts through
 * moveOrInsert(), so an existing item is moved by moveBefore() and new items are inserted as before. The override
 * is an own property of that one container for the duration of the update, never a global patch.
 */
class MovingRepeatDirective extends LitRepeatDirective {
  update(part, args) {
    const container = part.parentNode;
    const shim = Boolean(nativeInsertBefore) && typeof container?.moveBefore === 'function' && !Object.hasOwn(container, 'insertBefore');
    if (shim) container.insertBefore = movingInsertBefore;
    try {
      return super.update(part, args);
    } finally {
      if (shim) delete container.insertBefore;
    }
  }
}

/** repeat(items, keyFn, template): keyed list (same API as lit's) whose reorders keep focus and motion. */
export const repeat = directive(MovingRepeatDirective);

// ---- vars(): CSSOM-only custom properties (CSP-safe replacement for styleMap) ----------------

class VarsDirective extends Directive {
  constructor(partInfo) {
    super(partInfo);
    if (partInfo.type !== PartType.ELEMENT) throw new Error('vars() must be used in element position: <div ${vars({...})}>');
    this.previous = new Set();
  }

  render() {
    return noChange;
  }

  update(part, [properties]) {
    const style = part.element.style;
    const next = new Set();
    for (const [name, value] of Object.entries(properties ?? {})) {
      if (value === null || value === undefined || value === '') continue;
      if (!name.startsWith('--')) throw new Error(`vars() only sets custom properties, got "${name}"`);
      style.setProperty(name, String(value));
      next.add(name);
    }
    for (const name of this.previous) if (!next.has(name)) style.removeProperty(name);
    this.previous = next;
    return noChange;
  }
}

/** Element directive: sets/removes CSS custom properties through CSSOM. */
export const vars = directive(VarsDirective);

// ---- Component base class ------------------------------------------------------------------

/**
 * Light-DOM custom element with lifecycle.
 *
 *   class Shelf extends Component {
 *     static props = ['items', 'heading'];      // reactive properties (setting one re-renders)
 *     connected() { this.listen(window, 'resize', ...); this.subscribe(userState, () => this.requestUpdate()); }
 *     render() { return html`…`; }
 *     disconnected() { … }                       // optional; the signal/subscriptions are already cleaned up
 *   }
 *   defineComponent('snacks-shelf', Shelf);
 *
 * Disconnection is confirmed a microtask later, so a keyed repeat() move (disconnect+reconnect)
 * keeps state instead of tearing down.
 */
export class Component extends HTMLElement {
  static props = [];

  #controller = null;
  #cleanups = [];
  #queued = false;
  #mounted = false;
  #values = Object.create(null);

  connectedCallback() {
    if (this.#mounted) return; // moved within the DOM
    this.#mounted = true;
    this.#controller = new AbortController();
    // Properties assigned before the element upgraded are shadowed by own properties; re-apply them.
    for (const name of this.constructor.props) {
      if (Object.prototype.hasOwnProperty.call(this, name)) {
        const value = this[name];
        delete this[name];
        this[name] = value;
      }
    }
    this.connected?.();
    this.update();
  }

  disconnectedCallback() {
    queueMicrotask(() => {
      if (this.isConnected || !this.#mounted) return;
      this.#mounted = false;
      this.#controller.abort();
      for (const fn of this.#cleanups.splice(0).reverse()) {
        try {
          fn();
        } catch (error) {
          reportError(error);
        }
      }
      this.disconnected?.();
    });
  }

  /** Aborts when the component is removed. Pass to fetches and addEventListener. */
  get signal() {
    return this.#controller?.signal;
  }

  get mounted() {
    return this.#mounted;
  }

  onCleanup(fn) {
    this.#cleanups.push(fn);
  }

  listen(target, type, fn, options = {}) {
    target.addEventListener(type, fn, { ...options, signal: this.signal });
  }

  /** Subscribes to anything with subscribe(fn) → unsubscribe; ends with the component. */
  subscribe(source, fn) {
    const off = source.subscribe(fn);
    this.#cleanups.push(off);
    return off;
  }

  requestUpdate() {
    if (this.#queued) return;
    this.#queued = true;
    queueMicrotask(() => {
      this.#queued = false;
      if (this.#mounted) this.update();
    });
  }

  update() {
    render(this.render(), this, { host: this });
    this.updated?.();
  }

  render() {
    return nothing;
  }

  /** Internal: reactive property storage used by defineComponent accessors. */
  _get(name) {
    return this.#values[name];
  }

  _set(name, value) {
    if (Object.is(this.#values[name], value)) return;
    this.#values[name] = value;
    if (this.#mounted) this.requestUpdate();
  }
}

/** Defines reactive accessors for `static props` and registers the element (idempotent). */
export function defineComponent(tag, ComponentClass) {
  if (customElements.get(tag)) return ComponentClass;
  for (const name of ComponentClass.props ?? []) {
    if (Object.getOwnPropertyDescriptor(ComponentClass.prototype, name)) continue;
    Object.defineProperty(ComponentClass.prototype, name, {
      get() {
        return this._get(name);
      },
      set(value) {
        this._set(name, value);
      },
      configurable: true,
    });
  }
  customElements.define(tag, ComponentClass);
  return ComponentClass;
}

function reportError(error) {
  if (typeof globalThis.reportError === 'function') globalThis.reportError(error);
  else console.error(error);
}
