// The cursors of the others in the open file, and what this browser tells about its own.
// Only the drawing needs a DOM.
import {
  Decoration, EditorView, StateEffect, StateField, Transaction, WidgetType, getSyncedVersion, sendableUpdates,
} from "../lib/codemirror.js";

const wait = 100;

export const setCursor = StateEffect.define();
export const clearCursor = StateEffect.define();

// connection → { name, color, anchor, head, moves }; moves counts, so that the name shows again.
// After text arrived at a cursor, "stayed" holds the place that its owner reports if someone else typed it.
export const cursorField = StateField.define({
  create: () => new Map(),
  update(cursors, transaction) {
    let next = cursors;
    if (transaction.docChanged && cursors.size > 0) {
      const remote = Boolean(transaction.annotation(Transaction.remote));
      // What arrives was typed by others: the cursor goes behind it. Own text stays behind the cursor of others.
      const side = remote ? 1 : -1;
      next = new Map([...cursors].map(([connection, cursor]) => [connection, {
        ...cursor,
        anchor: transaction.changes.mapPos(cursor.anchor, side),
        head: transaction.changes.mapPos(cursor.head, side),
        stayed: stayedAfter(cursor, transaction.changes, remote),
      }]));
    }

    for (const effect of transaction.effects) {
      if (effect.is(setCursor)) {
        const { connection, name, color } = effect.value;
        const within = (position) => Math.min(Math.max(position, 0), transaction.newDoc.length);
        const anchor = within(effect.value.anchor);
        const head = within(effect.value.head);
        const old = next.get(connection);
        const expected = old?.stayed ?? old;
        const still = old && expected.anchor === anchor && expected.head === head;
        const moves = old ? old.moves + (still ? 0 : 1) : 0;
        next = new Map(next).set(connection, { name, color, anchor, head, moves });
      } else if (effect.is(clearCursor) && next.has(effect.value)) {
        next = new Map(next);
        next.delete(effect.value);
      }
    }

    return next;
  },
});

// The author of a change is not known here. The next message of the owner tells: behind the new text
// if they typed it, still before it if someone else did.
function stayedAfter({ anchor, head, stayed }, changes, remote) {
  const before = (position) => changes.mapPos(position, -1);
  if (stayed) {
    return { anchor: before(stayed.anchor), head: before(stayed.head) };
  }

  if (!remote || !changes.touchesRange(head)) {
    return undefined;
  }

  if (before(head) !== changes.mapPos(head, 1)) {
    return { anchor: before(anchor), head: before(head) };
  }

  // Text was only deleted. Up to the cursor, its owner did it (backspace): no reported place counts as staying.
  let backspace = false;
  changes.iterChangedRanges((from, to) => {
    backspace ||= from < head && to === head;
  });
  return backspace ? { anchor: -1, head: -1 } : undefined;
}

// Whether a name must open to the left of its cursor, because there is no room on the right.
export function opensLeft(cursorX, nameWidth, rightEdge) {
  return cursorX + nameWidth > rightEdge;
}

// A name has a size only after it is drawn, so its side is chosen in a measure step.
const placeNames = {
  read(view) {
    const edge = view.scrollDOM.getBoundingClientRect().left + view.scrollDOM.clientWidth;
    return [...view.contentDOM.querySelectorAll(".cm-person-name")].map((label) => ({
      label,
      left: opensLeft(label.parentElement.getBoundingClientRect().left, label.offsetWidth, edge),
    }));
  },
  write(names) {
    for (const { label, left } of names) {
      label.classList.toggle("opens-left", left);
    }
  },
};

// The server counts in the confirmed text; this editor may have more. A cursor stays before own new text.
export function toLocal(state, position) {
  return sendableUpdates(state).reduce((at, update) => update.changes.mapPos(at, -1), position);
}

class CursorWidget extends WidgetType {
  constructor({ name, color, moves }) {
    super();
    this.name = name;
    this.color = color;
    this.moves = moves;
  }

  // A widget that is not equal is drawn anew, and its name starts to fade again.
  eq(other) {
    return other.name === this.name && other.color === this.color && other.moves === this.moves;
  }

  toDOM() {
    const line = document.createElement("span");
    line.className = `cm-person-cursor person-${this.color}`;
    const label = document.createElement("span");
    label.className = "cm-person-name";
    label.textContent = this.name;
    line.append("\u2060", label); // a word joiner: it gives the line its height and allows no line break
    return line;
  }
}

function draw(cursors) {
  const ranges = [];
  for (const cursor of cursors.values()) {
    if (cursor.anchor !== cursor.head) {
      ranges.push(Decoration.mark({ class: `cm-person-selection person-${cursor.color}` })
        .range(Math.min(cursor.anchor, cursor.head), Math.max(cursor.anchor, cursor.head)));
    }

    ranges.push(Decoration.widget({ widget: new CursorWidget(cursor), side: -1 }).range(cursor.head));
  }

  return Decoration.set(ranges, true);
}

export function cursorExtension() {
  return [
    cursorField,
    EditorView.decorations.from(cursorField, draw),
    EditorView.updateListener.of((update) => update.view.requestMeasure(placeNames)),
  ];
}

export class CursorSender {
  #item;
  #send;
  #state = null; // the newest one seen
  #timer = null;
  #sent = ""; // the last message, as text

  constructor({ item, send }) {
    this.#item = item;
    this.#send = send;
  }

  changed(state) {
    this.#state = state;
    if (this.#timer === null && this.#news() !== null) {
      this.#timer = setTimeout(() => {
        this.#timer = null;
        const message = this.#news();
        if (message !== null) {
          this.#sent = JSON.stringify(message);
          this.#send(message);
        }
      }, wait);
    }
  }

  stop() {
    clearTimeout(this.#timer);
    this.#timer = null;
  }

  // The message to send now, or null. Unconfirmed text has no position on the server yet.
  #news() {
    if (sendableUpdates(this.#state).length > 0) {
      return null;
    }

    const { anchor, head } = this.#state.selection.main;
    const message = { type: "cursor", item: this.#item, version: getSyncedVersion(this.#state), anchor, head };
    return JSON.stringify(message) === this.#sent ? null : message;
  }
}
