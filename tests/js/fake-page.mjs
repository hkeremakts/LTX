// A small stand-in for the page, so that modules that need a DOM run under node. Not a test file.
// editor.js and history.js get an EditorView without a DOM; all the rest of CodeMirror is real.
// app.js gets a PDF column that does nothing.
import { registerHooks } from "node:module";
import * as codemirror from "../../src/Ltx/wwwroot/lib/codemirror.js";

const real = codemirror.EditorView;
export const views = []; // every EditorView that was made

class FakeEditorView {
  static decorations = real.decorations;
  static updateListener = real.updateListener;
  static contentAttributes = real.contentAttributes;
  static lineWrapping = real.lineWrapping;
  static editable = real.editable;
  static scrollIntoView = real.scrollIntoView;
  static domEventHandlers = real.domEventHandlers;
  static domEventObservers = real.domEventObservers;

  constructor({ state }) {
    this.state = state;
    this.scrolls = []; // positions that were scrolled to the middle
    views.push(this);
  }

  setState(state) {
    this.state = state;
  }

  dispatch(spec) {
    const transaction = spec.startState ? spec : this.state.update(spec);
    this.state = transaction.state;
    for (const effect of transaction.effects) {
      if (effect.value?.range && effect.value.y === "center") {
        this.scrolls.push(effect.value.range.head);
      }
    }

    for (const listener of this.state.facet(real.updateListener)) {
      listener({ state: this.state, transactions: [transaction], docChanged: transaction.docChanged, view: this });
    }
  }

  focus() {}
  destroy() {}
  requestMeasure() {}
}

globalThis.FakeEditorView = FakeEditorView;
const module = (source) => ({ url: `data:text/javascript,${encodeURIComponent(source)}`, shortCircuit: true });
registerHooks({
  resolve(specifier, context, next) {
    if (specifier === "../lib/codemirror.js" && /\/js\/(editor|history)\.js$/.test(context.parentURL)) {
      const url = new URL(specifier, context.parentURL).href;
      return module(`export * from "${url}"; export const EditorView = globalThis.FakeEditorView;`);
    }

    if (specifier === "./pdf.js" && context.parentURL.endsWith("/js/app.js")) {
      return module("export class PdfPane { show() {} clear() {} }");
    }

    return next(specifier, context);
  },
});

function target() {
  const listeners = new Map();
  return {
    addEventListener(type, run) {
      listeners.set(type, [...(listeners.get(type) ?? []), run]);
    },
    removeEventListener(type, run) {
      listeners.set(type, (listeners.get(type) ?? []).filter((one) => one !== run));
    },
    // Calls the listeners and the on… property, and returns the event.
    fire(type, more = {}) {
      const event = {
        type,
        target: this,
        defaultPrevented: false,
        preventDefault() {
          this.defaultPrevented = true;
        },
        stopPropagation() {},
        ...more,
      };
      this[`on${type}`]?.(event);
      for (const run of listeners.get(type) ?? []) {
        run(event);
      }

      return event;
    },
    dispatchEvent(event) {
      this.fire(event.type);
    },
  };
}

export function fakeElement() {
  const found = new Map();
  const properties = new Map();
  return Object.assign(target(), {
    hidden: false,
    inert: false,
    disabled: false,
    open: false,
    textContent: "",
    value: "",
    className: "",
    dataset: {},
    children: [],
    offsetParent: null,
    style: {
      setProperty: (name, value) => properties.set(name, value),
      getPropertyValue: (name) => properties.get(name) ?? "",
    },
    classList: { add() {}, remove() {}, toggle() {} },
    append(...nodes) {
      this.children.push(...nodes);
    },
    replaceChildren(...nodes) {
      this.children = nodes;
    },
    setAttribute(name, value) {
      this[name] = value;
    },
    getAttribute(name) {
      return this[name] ?? null;
    },
    removeAttribute(name) {
      delete this[name];
    },
    toggleAttribute() {},
    contains: () => false,
    focus() {},
    reset() {},
    click() {
      this.fire("click");
    },
    showModal() {
      this.open = true;
    },
    close() {
      if (this.open) {
        this.open = false;
        this.fire("close");
      }
    },
    querySelector(selector) {
      if (!found.has(selector)) {
        found.set(selector, fakeElement());
      }

      return found.get(selector);
    },
    querySelectorAll: () => [],
  });
}

// Puts document, window and location into the global scope. "all" answers querySelectorAll by selector.
export function fakePage(all = {}) {
  const elements = new Map();
  const element = (id) => {
    if (!elements.has(id)) {
      elements.set(id, fakeElement());
    }

    return elements.get(id);
  };
  const queries = fakeElement();
  globalThis.document = Object.assign(target(), {
    activeElement: null,
    getElementById: element,
    createElement: fakeElement,
    querySelector: (selector) => queries.querySelector(selector),
    querySelectorAll: (selector) => all[selector] ?? [],
  });
  globalThis.window = Object.assign(target(), { open() {}, confirm: () => true });
  globalThis.location = {
    hash: "",
    href: "https://ltx.test/",
    protocol: "https:",
    replace(hash) {
      this.hash = hash;
      queueMicrotask(() => window.fire("hashchange"));
    },
    assign() {},
    reload() {},
  };
  return element;
}

// An answer of the server, as fetch gives it.
export function response(status, body, headers = {}) {
  return {
    ok: status < 300,
    status,
    json: async () => body,
    headers: { get: (name) => headers[name] ?? null },
  };
}

export async function settle() {
  for (let i = 0; i < 10; i++) {
    await new Promise((resolve) => setImmediate(resolve));
  }
}
