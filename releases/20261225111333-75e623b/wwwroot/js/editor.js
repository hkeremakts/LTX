// The editor of the open text file, and whether what was typed is saved.
import {
  Compartment, Decoration, EditorState, EditorView, HighlightStyle, StateEffect, StateField, StreamLanguage,
  Transaction, bracketMatching, defaultKeymap, drawSelection, highlightActiveLine, highlightActiveLineGutter,
  highlightSelectionMatches, highlightSpecialChars, getSyncedVersion, history, historyKeymap, indentWithTab, keymap,
  lineNumbers, search, searchKeymap, stex, syntaxHighlighting, tags,
} from "../lib/codemirror.js";
import { post } from "./api.js";
import { errorLines } from "./build.js";
import { CursorSender, clearCursor, cursorExtension, cursorField, setCursor, toLocal } from "./cursors.js";
import * as panel from "./history.js";
import { FileSync } from "./sync.js";

const element = (id) => document.getElementById(id);
const longest = 2_000_000; // characters; the server refuses more
const patience = 5000; // how long a wish to follow waits for the cursor
const readOnly = new Compartment();
const language = new Compartment();

const colours = HighlightStyle.define([
  { tag: tags.keyword, class: "tok-keyword" },
  { tag: tags.tagName, class: "tok-keyword" },
  { tag: tags.atom, class: "tok-atom" },
  { tag: tags.number, class: "tok-atom" },
  { tag: tags.string, class: "tok-string" },
  { tag: tags.comment, class: "tok-comment" },
  { tag: tags.bracket, class: "tok-bracket" },
  { tag: tags.invalid, class: "tok-invalid" },
]);

let clientId = null; // one per opened page, kept across reconnects
let send = () => {};
let connected = false; // a project is open
let online = false;
let view = null;
let file = null; // { id, path, sync, blocked }; sync is null until the text is here
let turn = 0; // only the newest wish to show a file counts
const opens = new Map(); // item → opens without a version that are not answered yet
let waiting = [];
let cursors = null; // tells the others where the own cursor is, while online
let others = []; // the other people of the project
let following = null; // the connection whose cursor is to be scrolled to once it is known
let followTimer = null;
let problems = []; // of the last build of the project
let jump = null; // { item, line } to go to once the text is here

const setErrorLines = StateEffect.define();

// The marks move with the text until the next build replaces them.
const errorField = StateField.define({
  create: () => Decoration.none,
  update(marks, transaction) {
    let next = marks.map(transaction.changes);
    for (const effect of transaction.effects) {
      if (effect.is(setErrorLines)) {
        const { doc } = transaction.state;
        next = Decoration.set(effect.value
          .filter((line) => line <= doc.lines)
          .map((line) => Decoration.line({ class: "cm-error-line" }).range(doc.line(line).from)));
      }
    }

    return next;
  },
  provide: (field) => EditorView.decorations.from(field),
});

function markErrors() {
  if (file?.sync) {
    view.dispatch({ effects: setErrorLines.of(errorLines(problems, file.path)) });
  }
}

export function showProblems(list) {
  problems = list;
  markErrors();
}

// Puts the cursor on a line of a file that is shown, now or as soon as its text is here.
export function goToLine(item, line) {
  jump = { item, line };
  jumpNow();
}

function jumpNow() {
  if (!jump || !file?.sync || file.id !== jump.item) {
    return;
  }

  const { doc } = view.state;
  const { from } = doc.line(Math.min(Math.max(jump.line, 1), doc.lines));
  jump = null;
  view.dispatch({
    selection: { anchor: from },
    effects: EditorView.scrollIntoView(from, { y: "center" }),
    userEvent: "select",
  });
  view.focus();
}

export const fileId = () => file?.id ?? null;

export const isUnsaved = () => Boolean(file?.sync?.unsaved(view.state));

// Resolves as soon as nothing is unsaved, or what is unsaved cannot be saved any more.
export function saved() {
  return new Promise((resolve) => {
    waiting.push(resolve);
    settle();
  });
}

function settle() {
  showState();
  if (file?.blocked || !isUnsaved()) {
    const done = waiting;
    waiting = [];
    for (const resolve of done) {
      resolve();
    }
  }
}

function showState() {
  let text = "";
  if (connected) {
    if (!online) {
      text = "Offline – your text is kept in this tab";
    } else if (file?.blocked && isUnsaved()) {
      text = "Not saved";
    } else {
      text = isUnsaved() ? "Saving…" : "Saved";
    }
  }

  element("save-state").textContent = text;
}

// Takes the function that sends on the connection of the project.
export function attach(sendMessage) {
  send = sendMessage;
  connected = true;
  showState();
}

// Forgets the file and the connection.
export function reset() {
  send = () => {};
  connected = false;
  online = false;
  turn++;
  drop();
  opens.clear();
  settle();
}

function drop() {
  file?.sync?.disconnected(); // stops its timer
  stopCursors();
  unfollow();
  jump = null;
  file = null;
  panel.close();
  panel.available(false);
  element("code").hidden = true;
  element("blocked").hidden = true;
}

// Shows a text file, or none. False if the text that cannot be saved is not to be lost. Null if a
// newer call came while waiting for the save; that one decides what is shown.
export async function show(item) {
  const wish = ++turn;
  if (file && file.id !== item?.id && isUnsaved()) {
    await saved();
    if (wish !== turn) {
      return null;
    }

    // Asked only now, because the file may also be refused while its save is waited for.
    if (file.blocked && isUnsaved()
      && !window.confirm("The text of this file that is not saved will be lost. Go on?")) {
      return false;
    }
  }

  if (file && file.id === item?.id) {
    if (file.path !== item.path) {
      file.path = item.path;
      if (file.sync) {
        view.dispatch({ effects: language.reconfigure(languageOf(item.path)) });
        markErrors();
      }
    }

    return true;
  }

  drop();
  if (item) {
    file = { id: item.id, path: item.path, sync: null, blocked: null };
    open();
  }

  settle();
  return true;
}

function open() {
  if (online) {
    opens.set(file.id, (opens.get(file.id) ?? 0) + 1);
    send({ type: "open", item: file.id });
  }
}

// True if this answer belongs to the newest open of the file that is shown.
function answersOpen(item) {
  const left = (opens.get(item) ?? 0) - 1;
  if (left >= 0) {
    opens.set(item, left);
  }

  return left <= 0 && file?.id === item && !file.sync;
}

function stopCursors() {
  cursors?.stop();
  cursors = null;
}

// A new sender each time, because the server knows nothing about the cursor of a new connection.
function startCursors() {
  stopCursors();
  cursors = new CursorSender({ item: file.id, send: (message) => send(message) });
  cursors.changed(view.state);
}

// Takes the new list of the others and removes the cursors of those who are not in this file.
export function showPeople(list) {
  others = list;
  if (file && !others.some((one) => one.connection === following && one.item === file.id)) {
    unfollow();
  }

  if (!file?.sync) {
    return;
  }

  const here = new Set(others.filter((one) => one.item === file.id).map((one) => one.connection));
  const gone = [...view.state.field(cursorField).keys()].filter((connection) => !here.has(connection));
  if (gone.length > 0) {
    view.dispatch({ effects: gone.map((connection) => clearCursor.of(connection)) });
  }
}

// Scrolls to the cursor of a person, now or as soon as it arrives.
export function follow(connection) {
  unfollow();
  following = connection;
  followTimer = setTimeout(unfollow, patience);
  scrollToFollowed();
}

function unfollow() {
  clearTimeout(followTimer);
  following = null;
}

function scrollToFollowed() {
  const cursor = file?.sync && view.state.field(cursorField).get(following);
  if (cursor) {
    unfollow();
    view.dispatch({ effects: EditorView.scrollIntoView(cursor.head, { y: "center" }) });
  }
}

function showCursor({ connection, item, version, anchor, head }) {
  const person = others.find((one) => one.connection === connection);
  if (!person || !file?.sync || item !== file.id || version !== getSyncedVersion(view.state)) {
    return;
  }

  view.dispatch({
    effects: setCursor.of({
      connection,
      name: person.name,
      color: person.color,
      anchor: toLocal(view.state, anchor),
      head: toLocal(view.state, head),
    }),
  });
  if (following === connection) {
    scrollToFollowed();
  }
}

export function setOnline(value) {
  online = value;
  if (!online) {
    opens.clear();
    file?.sync?.disconnected();
    stopCursors();
  } else if (file && !file.blocked) {
    if (file.sync) {
      file.sync.reconnected(view.state);
    } else {
      open();
    }
  }

  showState();
}

export function receive(message) {
  if (message.type === "cursor") {
    showCursor(message);
    return;
  }

  if (message.type === "doc") {
    if (answersOpen(message.item)) {
      load(message);
    }

    return;
  }

  if (!["updates", "stale", "rejected", "closed"].includes(message.type)) {
    return;
  }

  const refused = message.type === "rejected" || message.type === "closed";
  if (refused && file && !file.sync && message.item === file.id) {
    if (answersOpen(message.item)) {
      element("file-title").textContent = `${file.path} cannot be shown.`;
    }

    return;
  }

  if (refused && opens.get(message.item) > 0) {
    opens.set(message.item, opens.get(message.item) - 1);
  }

  if (!file?.sync || message.item !== file.id) {
    return;
  }

  if (message.type === "updates") {
    panel.changed();
  }

  if (refused) {
    block(message.type);
  } else if (!file.blocked) {
    file.restoreFailed = false; // the server still takes the file
    const transaction = file.sync.receive(view.state, message);
    if (transaction) {
      view.dispatch(transaction);
    }

    // The first answer on a new connection: the file is open again.
    if (message.type === "updates" && !cursors) {
      startCursors();
    }
  }

  settle();
}

const languageOf = (path) => (/\.(tex|sty|cls)$/i.test(path) ? StreamLanguage.define(stex) : []);

function load({ version, text }) {
  clientId ??= crypto.randomUUID();
  const sync = new FileSync({
    item: file.id,
    version,
    clientId,
    send: (message) => send(message),
    tooLarge: () => {
      block("rejected");
      settle();
    },
  });
  const state = EditorState.create({
    doc: text,
    extensions: [
      lineNumbers(),
      highlightActiveLineGutter(),
      highlightSpecialChars(),
      history(),
      drawSelection(),
      highlightActiveLine(),
      bracketMatching(),
      highlightSelectionMatches(),
      search(),
      keymap.of([...searchKeymap, ...historyKeymap, ...defaultKeymap, indentWithTab]),
      EditorView.lineWrapping,
      EditorView.contentAttributes.of({ "aria-labelledby": "file-title" }),
      // CodeMirror would insert the text of a dropped file.
      EditorView.domEventHandlers({ drop: (event) => Boolean(event.dataTransfer?.types.includes("Files")) }),
      syntaxHighlighting(colours),
      language.of(languageOf(file.path)),
      readOnly.of(EditorState.readOnly.of(false)),
      // A text that the server cannot take must not get into the unsaved changes.
      EditorState.transactionFilter.of((transaction) => (
        !transaction.annotation(Transaction.remote)
          && transaction.newDoc.length > longest
          && transaction.newDoc.length > transaction.startState.doc.length ? [] : transaction)),
      EditorView.updateListener.of((update) => {
        // Whoever goes on working is not pulled away any more.
        if (update.transactions.some((one) => ["select", "input", "delete"].some((kind) => one.isUserEvent(kind)))) {
          unfollow();
        }

        if (update.docChanged || update.transactions.length > 0) {
          sync.changed(update.state);
          cursors?.changed(update.state);
          settle();
        }
      }),
      sync.extension(),
      cursorExtension(),
      errorField,
    ],
  });
  if (view) {
    view.setState(state);
  } else {
    view = new EditorView({ state, parent: element("code") });
  }

  file.sync = sync;
  panel.available(true);
  element("code").hidden = false;
  startCursors();
  markErrors();
  jumpNow();
  settle();
}

// The server takes no more changes: the text stays, read-only, with ways out.
function block(reason) {
  file.blocked = reason;
  file.sync.disconnected();
  stopCursors(); // a file that is opened again gets a new sender
  view.dispatch({ effects: readOnly.reconfigure(EditorState.readOnly.of(true)) });
  let text = "This change could not be saved. Your text is still here.";
  if (reason === "closed") {
    text = file.restoreFailed
      ? "This file cannot be restored on its own, because its folder or project was deleted. "
        + "Restore that first. Your text is still here."
      : "This file was deleted. Your text is still here.";
  }

  file.restoreFailed = false;
  element("blocked-text").textContent = text;
  element("restore").hidden = reason !== "closed";
  element("blocked").hidden = false;
}

function unblock() {
  file.blocked = null;
  view.dispatch({ effects: readOnly.reconfigure(EditorState.readOnly.of(false)) });
  element("blocked").hidden = true;
  if (online) {
    file.sync.reconnected(view.state);
  }

  settle();
}

async function restore() {
  const current = file;
  const button = element("restore");
  button.disabled = true;
  try {
    await post(`api/items/${current.id}/restore`);
  } catch (error) {
    if (error.code !== "not_found") {
      element("blocked-text").textContent = error.message;
      return;
    }

    // Someone else may have restored it, so the server is asked again below. If it still
    // says closed, the message tells that restoring did not work.
    current.restoreFailed = true;
  } finally {
    button.disabled = false;
  }

  if (file === current && current.blocked) {
    unblock();
  }
}

function download() {
  const address = URL.createObjectURL(new Blob([view.state.doc.toString()], { type: "text/plain" }));
  const link = Object.assign(document.createElement("a"), {
    href: address,
    download: file.path.slice(file.path.lastIndexOf("/") + 1),
  });
  link.click();
  setTimeout(() => URL.revokeObjectURL(address), 1000);
}

export function initEditor() {
  panel.init(() => (file?.sync ? {
    id: file.id,
    view,
    blocked: Boolean(file.blocked),
    shared: others.some((one) => one.item === file.id),
  } : null));
  // Not the scroll event, which our own scrolling fires too.
  for (const type of ["wheel", "touchstart", "pointerdown"]) {
    element("code").addEventListener(type, unfollow, { passive: true });
  }

  element("download-mine").addEventListener("click", download);
  element("reload").addEventListener("click", () => location.reload());
  element("restore").addEventListener("click", restore);
  window.addEventListener("beforeunload", (event) => {
    if (isUnsaved()) {
      event.preventDefault();
      event.returnValue = "";
    }
  });
}
