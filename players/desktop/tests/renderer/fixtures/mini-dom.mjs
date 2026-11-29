// A minimal DOM for focus-engine tests: elements with attributes, a tree, a small CSS selector engine
// (lists, compounds of tag / #id / .class / [attr] / [attr="v"] / [attr^="v"] / :not() / :scope, descendant and child
// combinators), focus, and layout supplied by the test (rects per element) with every rect read counted.
//
//   const dom = createDom({ width: 1920, height: 1080 });
//   const zone = dom.el('div', { 'data-focus-zone': 'row' });
//   dom.root.append(zone);                    // dom.root = #app inside <body>
//   dom.layout(element, { left, top, width, height })   // its rect (absent: 0×0, no client rects)
//   dom.install()                              // globalThis.document / window / getComputedStyle / CSS / innerWidth …
//   dom.reads.count(element?)                  // rect reads (getBoundingClientRect + getClientRects), all or one element

const cache = new Map();

function splitTop(text, separator) {
  const parts = [];
  let depth = 0;
  let quote = null;
  let start = 0;
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (quote) {
      if (c === quote) quote = null;
    } else if (c === '"' || c === "'") quote = c;
    else if (c === '(' || c === '[') depth++;
    else if (c === ')' || c === ']') depth--;
    else if (c === separator && depth === 0) {
      parts.push(text.slice(start, i));
      start = i + 1;
    }
  }
  parts.push(text.slice(start));
  return parts.map((part) => part.trim()).filter(Boolean);
}

/** "a > b c" → [{ compound: 'a' }, { combinator: '>', compound: 'b' }, { combinator: ' ', compound: 'c' }] */
function splitComplex(text) {
  const steps = [];
  let i = 0;
  let combinator = null;
  while (i < text.length) {
    if (text[i] === ' ' || text[i] === '>') {
      let sawChild = false;
      while (i < text.length && (text[i] === ' ' || text[i] === '>')) {
        if (text[i] === '>') sawChild = true;
        i++;
      }
      combinator = sawChild ? '>' : ' ';
      continue;
    }
    let depth = 0;
    let quote = null;
    let start = i;
    for (; i < text.length; i++) {
      const c = text[i];
      if (quote) {
        if (c === quote) quote = null;
        continue;
      }
      if (c === '"' || c === "'") quote = c;
      else if (c === '(' || c === '[') depth++;
      else if (c === ')' || c === ']') depth--;
      else if ((c === ' ' || c === '>') && depth === 0) break;
    }
    steps.push({ combinator: steps.length ? combinator ?? ' ' : null, compound: text.slice(start, i) });
    combinator = null;
  }
  return steps;
}

function parseCompound(text) {
  const tests = [];
  let i = 0;
  const tag = /^[a-zA-Z][a-zA-Z0-9-]*|^\*/.exec(text);
  if (tag) {
    if (tag[0] !== '*') tests.push((el) => el.tagName === tag[0].toUpperCase());
    i = tag[0].length;
  }
  while (i < text.length) {
    const c = text[i];
    if (c === '#' || c === '.') {
      const name = /^[\w-]+/.exec(text.slice(i + 1))[0];
      tests.push(c === '#' ? (el) => el.getAttribute('id') === name : (el) => (el.getAttribute('class') ?? '').split(/\s+/).includes(name));
      i += 1 + name.length;
    } else if (c === '[') {
      const end = text.indexOf(']', i);
      const body = text.slice(i + 1, end);
      const m = /^([\w-]+)\s*(?:(\^?=)\s*["']?([^"']*)["']?)?$/.exec(body);
      const [, name, op, value] = m;
      if (!op) tests.push((el) => el.hasAttribute(name));
      else if (op === '=') tests.push((el) => el.getAttribute(name) === value);
      else tests.push((el) => (el.getAttribute(name) ?? '').startsWith(value));
      i = end + 1;
    } else if (text.startsWith(':not(', i)) {
      let depth = 1;
      let j = i + 5;
      for (; j < text.length && depth; j++) {
        if (text[j] === '(') depth++;
        else if (text[j] === ')') depth--;
      }
      const inner = compile(text.slice(i + 5, j - 1));
      tests.push((el, scope) => !inner(el, scope));
      i = j;
    } else if (text.startsWith(':scope', i)) {
      tests.push((el, scope) => el === scope);
      i += 6;
    } else {
      throw new Error(`mini-dom: unsupported selector part "${text.slice(i)}"`);
    }
  }
  return (el, scope) => tests.every((fn) => fn(el, scope));
}

function compileComplex(text) {
  const steps = splitComplex(text).map((step) => ({ ...step, test: parseCompound(step.compound) }));
  const matchAt = (el, index, scope) => {
    if (!el || el.nodeType !== 1) return false;
    const step = steps[index];
    if (!step.test(el, scope)) return false;
    if (index === 0) return true;
    if (step.combinator === '>') return matchAt(el.parentElement, index - 1, scope);
    for (let up = el.parentElement; up; up = up.parentElement) if (matchAt(up, index - 1, scope)) return true;
    return false;
  };
  return (el, scope) => matchAt(el, steps.length - 1, scope);
}

function compile(selector) {
  let fn = cache.get(selector);
  if (!fn) {
    const list = splitTop(selector, ',').map(compileComplex);
    fn = (el, scope) => list.some((test) => test(el, scope));
    cache.set(selector, fn);
  }
  return fn;
}

const kebab = (key) => `data-${key.replace(/[A-Z]/g, (c) => `-${c.toLowerCase()}`)}`;

export function createDom({ width = 1920, height = 1080 } = {}) {
  const reads = new Map(); // element → count
  let total = 0;
  const focusListeners = [];

  class Element {
    constructor(tag, attrs = {}) {
      this.nodeType = 1;
      this.tagName = tag.toUpperCase();
      this.attrs = new Map();
      this.children = [];
      this.parentElement = null;
      this.box = null; // { left, top, width, height } or null (no boxes)
      this.calls = [];
      for (const [name, value] of Object.entries(attrs)) if (value !== null && value !== undefined && value !== false) this.attrs.set(name, value === true ? '' : String(value));
      const self = this;
      this.dataset = new Proxy({}, {
        get: (_, key) => (typeof key === 'string' ? self.getAttribute(kebab(key)) ?? undefined : undefined),
        set: (_, key, value) => { self.setAttribute(kebab(key), String(value)); return true; },
        deleteProperty: (_, key) => { self.removeAttribute(kebab(key)); return true; },
        has: (_, key) => self.hasAttribute(kebab(key)),
      });
      this.style = { setProperty() {}, removeProperty() {}, getPropertyValue: () => '' };
    }

    get parentNode() { return this.parentElement ?? (this === doc.documentElement ? doc : null); }
    get isConnected() {
      let node = this;
      while (node.parentElement) node = node.parentElement;
      return node === doc.documentElement;
    }
    get firstChild() { return this.children[0] ?? null; }
    get lastChild() { return this.children.at(-1) ?? null; }
    get id() { return this.getAttribute('id') ?? ''; }
    get disabled() { return this.hasAttribute('disabled') && /^(BUTTON|INPUT|SELECT|TEXTAREA)$/.test(this.tagName); }
    get hidden() { return this.hasAttribute('hidden'); }
    set hidden(on) { this.toggleAttribute('hidden', Boolean(on)); }
    get inert() { return this.hasAttribute('inert'); }
    set inert(on) { this.toggleAttribute('inert', Boolean(on)); }
    get tabIndex() {
      const value = this.getAttribute('tabindex');
      if (value !== null) return Number(value);
      return /^(A|BUTTON|INPUT|SELECT|TEXTAREA)$/.test(this.tagName) ? 0 : -1;
    }
    get classList() { return { contains: (name) => (this.getAttribute('class') ?? '').split(/\s+/).includes(name) }; }

    getAttribute(name) { return this.attrs.has(name) ? this.attrs.get(name) : null; }
    setAttribute(name, value) { this.attrs.set(name, String(value)); }
    removeAttribute(name) { this.attrs.delete(name); }
    hasAttribute(name) { return this.attrs.has(name); }
    toggleAttribute(name, force) {
      const on = force === undefined ? !this.attrs.has(name) : Boolean(force);
      if (on) this.attrs.set(name, this.attrs.get(name) ?? '');
      else this.attrs.delete(name);
      return on;
    }

    append(...nodes) {
      for (const node of nodes) {
        node.remove?.();
        node.parentElement = this;
        this.children.push(node);
      }
      return this;
    }
    remove() {
      if (!this.parentElement) return;
      const list = this.parentElement.children;
      list.splice(list.indexOf(this), 1);
      this.parentElement = null;
    }
    contains(node) {
      for (let up = node; up; up = up.parentElement) if (up === this) return true;
      return false;
    }
    *descendants() {
      for (const child of this.children) {
        yield child;
        yield* child.descendants();
      }
    }
    matches(selector) { return compile(selector)(this, this); }
    closest(selector) {
      const test = compile(selector);
      for (let el = this; el; el = el.parentElement) if (test(el, el)) return el;
      return null;
    }
    querySelectorAll(selector) {
      const test = compile(selector);
      const found = [];
      for (const el of this.descendants()) if (test(el, this)) found.push(el);
      return found;
    }
    querySelector(selector) {
      const test = compile(selector);
      for (const el of this.descendants()) if (test(el, this)) return el;
      return null;
    }

    getBoundingClientRect() {
      count(this);
      const b = this.box ?? { left: 0, top: 0, width: 0, height: 0 };
      return { left: b.left, top: b.top, width: b.width, height: b.height, right: b.left + b.width, bottom: b.top + b.height, x: b.left, y: b.top };
    }
    getClientRects() {
      count(this);
      return this.box && this.box.width && this.box.height ? [this.getRectNoCount()] : [];
    }
    getRectNoCount() {
      const b = this.box;
      return { left: b.left, top: b.top, width: b.width, height: b.height, right: b.left + b.width, bottom: b.top + b.height };
    }

    focus() {
      if (!this.isConnected || this.disabled || this.closest('[inert]') || this.closest('[hidden]') || !this.box) return;
      const focusable = this.matches('a[href], button, input, select, textarea, [tabindex]');
      if (!focusable) return;
      if (doc.activeElement === this) return;
      doc.activeElement = this;
      for (const fn of focusListeners) fn({ target: this });
    }
    blur() { if (doc.activeElement === this) doc.activeElement = doc.body; }
    scrollIntoView(options) { this.calls.push(['scrollIntoView', options]); }
    animate() { return { cancel() {}, play() {}, finished: Promise.resolve(), onfinish: null }; }
    dispatchEvent() { return true; }
    addEventListener() {}
    removeEventListener() {}
  }

  function count(el) {
    total += 1;
    reads.set(el, (reads.get(el) ?? 0) + 1);
  }

  const doc = {
    nodeType: 9,
    activeElement: null,
    documentElement: null,
    body: null,
    querySelector: (selector) => (doc.documentElement.matches(selector) ? doc.documentElement : doc.documentElement.querySelector(selector)),
    querySelectorAll: (selector) => [...(doc.documentElement.matches(selector) ? [doc.documentElement] : []), ...doc.documentElement.querySelectorAll(selector)],
    getElementById: (id) => doc.documentElement.querySelector(`#${id}`),
    elementFromPoint: () => null,
    hasFocus: () => true,
    addEventListener: (type, fn) => { if (type === 'focusin') focusListeners.push(fn); },
    removeEventListener() {},
    get scrollingElement() { return scroller; },
    contains: (node) => doc.documentElement.contains(node),
  };
  const scroller = { scrollHeight: height * 4, scrollTop: 0 };
  doc.documentElement = new Element('html');
  doc.body = new Element('body');
  doc.documentElement.append(doc.body);
  const root = new Element('div', { id: 'app' });
  doc.body.append(root);
  doc.activeElement = doc.body;

  const scrolls = [];
  const win = {
    document: doc,
    innerWidth: width,
    innerHeight: height,
    scrollY: 0,
    scrollTo(arg) {
      const top = typeof arg === 'object' ? arg.top : arguments[1];
      scrolls.push(top);
      win.scrollY = top;
    },
    performance: globalThis.performance,
    requestAnimationFrame: () => 0,
    cancelAnimationFrame() {},
    addEventListener() {},
    removeEventListener() {},
  };

  return {
    document: doc,
    window: win,
    root,
    scrolls,
    scroller,
    el: (tag, attrs, ...children) => {
      const element = new Element(tag, attrs);
      element.append(...children);
      return element;
    },
    layout(element, box) {
      element.box = box ? { left: box.left ?? 0, top: box.top ?? 0, width: box.width ?? 0, height: box.height ?? 0 } : null;
      return element;
    },
    reads: {
      count: (element) => (element ? reads.get(element) ?? 0 : total),
      inside: (container) => [...reads].reduce((sum, [el, n]) => sum + (container.contains(el) ? n : 0), 0),
      elements: (container) => [...reads.keys()].filter((el) => container.contains(el)),
      reset: () => { reads.clear(); total = 0; },
    },
    install() {
      globalThis.document = doc;
      globalThis.window = win;
      globalThis.innerWidth = width;
      globalThis.innerHeight = height;
      globalThis.getComputedStyle = () => ({ display: 'block', visibility: 'visible', getPropertyValue: () => '' });
      globalThis.CSS ??= { escape: (value) => String(value).replace(/["\\]/g, '\\$&') };
    },
  };
}
