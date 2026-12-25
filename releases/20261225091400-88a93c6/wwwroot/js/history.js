// The panel "History": who changed the open file and when, and the ways back.
import {
  EditorState, EditorView, getSyncedVersion, lineNumbers, sendableUpdates, unifiedMergeView,
} from "../lib/codemirror.js";
import { get } from "./api.js";
import { ownStep } from "./sync.js";
import { replaceChange, textsOf, undoChange } from "./undo.js";

const element = (id) => document.getElementById(id);
const pageSize = 50; // of the server
const attempts = 3;
const pause = 1000; // between two loads of the list
const gone = "This change is no longer in the text.";
const unchangeable = "This file cannot be changed now.";
const created = { id: 0, fromVersion: 0, toVersion: 0 };

let openFile = () => null; // { id, view, blocked, shared } of the editor, or null
let item = null; // the file of the open panel
let entries = []; // revisions, newest first
let complete = false; // the oldest revision is loaded
let selected = null; // the revision that is shown; "Created" has the id 0
let preview = null; // the read-only editor
let timer = null;
let loaded = 0; // when the list was asked for last
let loads = 0; // only the answer of the newest load of the list counts
let wish = 0; // only the newest wish to show an entry counts
let busy = false;
let switched = false; // the narrow page was turned to this column

function note(text) {
  element("history-note").textContent = text;
}

function label(revision) {
  if (revision === created) {
    return "Created";
  }

  const time = new Date(revision.endedAt);
  const clock = time.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  const today = time.toDateString() === new Date().toDateString();
  return `${revision.author}, ${today ? clock : `${time.toLocaleDateString()} ${clock}`}`;
}

function row(text, current, click) {
  const button = Object.assign(document.createElement("button"), { type: "button", className: "name" });
  button.textContent = text;
  button.setAttribute("aria-current", String(current));
  button.addEventListener("click", click);
  const line = Object.assign(document.createElement("li"), { className: "row" });
  line.append(button);
  return line;
}

function showList() {
  const all = complete ? [...entries, created] : entries;
  const rows = all.map((one) => row(label(one), one.id === selected?.id, () => select(one)));
  if (!complete && entries.length > 0) {
    rows.push(row("Show older", false, loadOlder));
  }

  element("history-list").replaceChildren(...rows);
}

function showButtons() {
  element("history-undo").disabled = busy || !selected || selected.id === created.id;
  element("history-back").disabled = busy || !selected;
}

// Loads the newest page and keeps the older entries that were loaded before.
async function loadList() {
  const id = item;
  const number = ++loads;
  loaded = Date.now();
  let page;
  try {
    page = await get(`api/items/${id}/history`);
  } catch (error) {
    if (item === id && number === loads) {
      note(error.message);
    }

    return;
  }

  if (item !== id || number !== loads) {
    return;
  }

  if (page.length < pageSize) {
    entries = page;
    complete = true;
  } else if (entries.some((one) => one.id >= page.at(-1).id)) {
    entries = [...page, ...entries.filter((one) => one.id < page.at(-1).id)];
  } else {
    entries = page;
    complete = false;
  }

  showList();

  await followSelected();
}

// If the selected entry has grown, its preview is loaded again: the buttons must act on what is shown.
async function followSelected() {
  const now = entries.find((one) => one.id === selected?.id);
  if (now && now.toVersion !== selected.toVersion) {
    await reloadPreview(now);
  }
}

async function loadOlder() {
  const id = item;
  const before = entries.at(-1).id;
  try {
    const page = await get(`api/items/${id}/history?before=${before}`);
    if (item === id && entries.at(-1).id === before) {
      entries = [...entries, ...page];
      complete = page.length < pageSize;
      showList();
    }
  } catch (error) {
    if (item === id) {
      note(error.message);
    }
  }
}

function dropPreview() {
  preview?.destroy();
  preview = null;
}

// The texts before and after the revision.
async function textsAt(id, { fromVersion: version, toVersion: to }) {
  const answer = await get(`api/items/${id}/changes?from=${version}`);
  return textsOf({ text: answer.text, from: version, to, updates: answer.updates.map((one) => one.changes) });
}

function previewState({ before, after }) {
  return EditorState.create({
    doc: after,
    extensions: [
      lineNumbers(),
      EditorView.lineWrapping,
      EditorState.readOnly.of(true),
      EditorView.editable.of(false),
      unifiedMergeView({ original: before, mergeControls: false }),
    ],
  });
}

// Shows the text after the revision, with what it changed.
async function select(revision) {
  const id = item;
  const mine = ++wish;
  selected = null;
  dropPreview();
  note("");
  showList();
  showButtons();
  let texts;
  try {
    texts = await textsAt(id, revision);
  } catch (error) {
    if (mine === wish) {
      note(error.message);
    }

    return;
  }

  if (mine !== wish) {
    return;
  }

  selected = revision;
  preview = new EditorView({ parent: element("history-view"), state: previewState(texts) });
  let first = null;
  replaceChange(texts.before, texts.after)?.iterChangedRanges((fromA) => {
    first = fromA;
  });
  if (first !== null) {
    preview.dispatch({ effects: EditorView.scrollIntoView(first, { y: "center" }) });
  }

  showList();
  showButtons();
  await followSelected();
}

// The selected entry has grown. Until its new text is here, the old one stays with the message and the
// buttons. The view is kept, so that it stays where the user has scrolled to.
async function reloadPreview(revision) {
  const id = item;
  const mine = wish; // not a new wish: a slow answer is still used when the next reload has started
  const outdated = () => mine !== wish || selected.toVersion >= revision.toVersion;
  let texts;
  try {
    texts = await textsAt(id, revision);
  } catch (error) {
    if (!outdated()) {
      note(error.message);
    }

    return;
  }

  if (!outdated()) {
    selected = revision;
    preview.setState(previewState(texts));
    showList();
  }
}

// The file of the panel, if it can still be changed.
function target(id) {
  const file = openFile();
  return item === id && file?.id === id && !file.blocked ? file : null;
}

// Says why nothing happens, if the panel still shows the file.
function refuse(id) {
  if (item === id) {
    note(unchangeable);
  }
}

// A change of the editor like typing, but marked so that it gets its own entry in the history.
function dispatch(view, changes) {
  const before = view.state.doc;
  view.dispatch({ changes, userEvent: ownStep });
  note(view.state.doc === before ? "The text would become too long." : "");
}

async function undo(id, revision) {
  const { fromVersion: version, toVersion: to } = revision;
  for (let attempt = 0; attempt < attempts; attempt++) {
    if (attempt > 0) {
      await new Promise((resolve) => setTimeout(resolve, 300));
    }

    const answer = await get(`api/items/${id}/changes?from=${version}`);
    const file = target(id);
    if (!file) {
      refuse(id);
      return;
    }

    // No await from here to the dispatch: the editor must not move on meanwhile.
    const { state } = file.view;
    const synced = getSyncedVersion(state);
    if (answer.version >= synced && synced >= to) {
      const changes = undoChange({
        text: answer.text,
        from: version,
        to,
        updates: answer.updates.slice(0, synced - version).map((one) => one.changes),
        pending: sendableUpdates(state).map((one) => one.changes),
      });
      if (changes) {
        dispatch(file.view, changes);
      } else {
        note(gone);
      }

      return;
    }
  }

  note("The text is still changing. Try again.");
}

async function goBack(id, revision) {
  const { toVersion: version } = revision;
  const { text } = await get(`api/items/${id}/changes?from=${version}`);
  const file = target(id);
  if (!file) {
    refuse(id);
    return;
  }

  const changes = replaceChange(file.view.state.doc.toString(), text);
  if (changes) {
    dispatch(file.view, changes);
  } else {
    note("The text is already like this.");
  }
}

async function act(action) {
  const id = item;
  const revision = selected;
  if (busy || !revision) {
    return;
  }

  const file = target(id);
  if (!file) {
    refuse(id);
    return;
  }

  if (file.shared && !window.confirm("Others have this file open. Go on?")) {
    return;
  }

  busy = true;
  note("");
  showButtons();
  try {
    await action(id, revision);
  } catch (error) {
    if (item === id) {
      note(error.message);
    }
  } finally {
    busy = false;
    showButtons();
  }
}

const pane = (name) => document.querySelector(`.panes button[data-pane="${name}"]`);

function open() {
  const file = openFile();
  if (!file) {
    return;
  }

  close();
  item = file.id;
  element("history").hidden = false;
  // On a narrow page the columns are shown one at a time.
  switched = element("frame").dataset.pane === "editor" && pane("pdf").offsetParent !== null;
  if (switched) {
    pane("pdf").click();
  }

  showList();
  showButtons();
  loadList();
}

export function close() {
  if (item === null) {
    return;
  }

  item = null;
  entries = [];
  complete = false;
  selected = null;
  wish++;
  clearTimeout(timer);
  timer = null;
  dropPreview();
  note("");
  element("history-list").replaceChildren();
  element("history").hidden = true;
  if (switched && element("frame").dataset.pane === "pdf") {
    pane("editor").click();
  }
}

// The open file got updates: the list is loaded again, at most once per second.
export function changed() {
  if (item !== null && timer === null) {
    timer = setTimeout(() => {
      timer = null;
      loadList();
    }, Math.max(0, loaded + pause - Date.now()));
  }
}

// Whether the editor shows a text whose history can be opened.
export function available(value) {
  element("history-open").disabled = !value;
}

export function init(current) {
  openFile = current;
  element("history-open").addEventListener("click", open);
  element("history-close").addEventListener("click", close);
  element("history-undo").addEventListener("click", () => act(undo));
  element("history-back").addEventListener("click", () => act(goBack));
  available(false);
}
