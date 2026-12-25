// The tree of one project, its live connection, the view of a file, and the dialogs.
import { get, post } from "./api.js";
import * as build from "./build.js";
import * as editor from "./editor.js";
import { Live } from "./live.js";
import { currentName } from "./name.js";
import * as people from "./people.js";
import { buildTree } from "./tree-model.js";
import { guardFileDrops, startUpload } from "./upload.js";

const element = (id) => document.getElementById(id);
const closed = new Set(); // folders the user has closed
let projectId = null;
let project = null;
let items = [];
let selected = null;
let shown = ""; // what the tree shows now, so that an unchanged tree is left alone
let asked = 0; // only the newest answer is shown
let live = null;
let liveProject = null; // may outlast projectId until the text is saved
let held = false; // another project was asked for while text was unsaved
let loadError = null; // { text, goingBack }: the message of the load that failed last
let question = 0; // only the newest question may use the dialog

export function loadFailed(text) {
  element("notice").textContent = text;
  loadError = { text, goingBack: false };
}

// Removes the message of a failed load, but no other one.
export function loadWorked() {
  if (loadError?.goingBack) {
    loadError.goingBack = false; // this load belongs to going back, so the message stays
    return;
  }

  if (loadError && element("notice").textContent === loadError.text) {
    element("notice").textContent = "";
  }

  loadError = null;
}

// Another address: the message goes, unless it says why the page went back to the list.
export function leaveNotice(toList) {
  if (!(toList && loadError?.goingBack)) {
    element("notice").textContent = "";
    loadError = null;
  }
}

export function create(tag, properties = {}, ...children) {
  const node = Object.assign(document.createElement(tag), properties);
  node.append(...children);
  return node;
}

export function button(text, onClick) {
  const node = create("button", { type: "button", textContent: text });
  node.addEventListener("click", onClick);
  return node;
}

// Asks for a text, or only for a yes when there is no label. The dialog stays open on an error.
export function ask({ title, text = "", label, value = "", action, run, after }) {
  const dialog = element("ask-dialog");
  const input = element("ask-input");
  const submit = element("ask-action");
  const number = ++question;
  element("ask-title").textContent = title;
  element("ask-text").textContent = text;
  element("ask-label").textContent = label ?? "";
  element("ask-label").hidden = input.hidden = label === undefined;
  element("ask-error").textContent = "";
  input.value = value;
  submit.textContent = action;
  submit.disabled = false;
  element("ask-cancel").onclick = () => dialog.close();
  element("ask-form").onsubmit = async (event) => {
    event.preventDefault();
    submit.disabled = true;
    element("ask-error").textContent = "";
    let result;
    try {
      result = await run(input.value);
      if (number === question) {
        dialog.close();
      }
    } catch (error) {
      if (number === question) {
        element("ask-error").textContent = error.message;
        submit.disabled = false;
      }
    }

    await after(result); // also after an error: others may have changed something
  };
  dialog.showModal();
}

// A list of deleted things, each with a button that restores it.
export async function showDeleted(title, load, restore, after) {
  const list = element("deleted-list");
  const message = element("deleted-error");
  const fill = async () => {
    const deleted = await load();
    list.replaceChildren(...deleted.map((one) => {
      const when = new Date(one.deletedAt).toLocaleString();
      const again = button("Restore", async () => {
        again.disabled = true;
        message.textContent = "";
        try {
          await restore(one.id);
          await fill();
        } catch (error) {
          message.textContent = error.message;
          again.disabled = false;
        }

        await after();
      });
      return create("li", {}, create("span", { className: "name", textContent: `${one.label} (${when})` }), again);
    }));
    if (deleted.length === 0) {
      list.replaceChildren(create("li", { textContent: "Nothing is deleted." }));
    }
  };
  element("deleted-title").textContent = title;
  message.textContent = "";
  list.replaceChildren();
  element("deleted-close").onclick = () => element("deleted-dialog").close();
  element("deleted-dialog").showModal();
  try {
    await fill();
  } catch (error) {
    message.textContent = error.message;
  }
}

function connect(id) {
  const url = new URL(`ws?project=${encodeURIComponent(id)}`, location.href);
  url.protocol = location.protocol === "https:" ? "wss:" : "ws:";
  liveProject = id;
  live = new Live({
    url: url.href,
    name: currentName(),
    openSocket: (address) => new WebSocket(address),
    onMessage: receive,
    onState: (state) => {
      editor.setOnline(state === "online");
      if (state === "offline") {
        showPeople([]); // the next connection sends a new list
        window.dispatchEvent(new Event("ltx:offline"));
      }
    },
    setTimer: (run, ms) => {
      setTimeout(run, ms);
    },
  });
  const current = live;
  editor.attach((message) => current.send(message));
  build.resetBuild(id);
  live.start();
}

function disconnect() {
  live?.stop();
  live = null;
  liveProject = null;
  editor.reset();
  build.resetBuild(null);
  showPeople([]);
}

function receive(message) {
  if (message.type === "tree") {
    takeTree(message);
  } else if (message.type === "welcome") {
    people.setSelf(message.connection);
    build.rejoined();
  } else if (message.type === "build") {
    build.receiveBuild(message);
  } else if (message.type === "people") {
    showPeople(message.people);
  } else {
    editor.receive(message);
  }
}

function showPeople(list) {
  people.setPeople(list);
  editor.showPeople(people.others());
  people.renderBar(element("people"), goTo);
  for (const marks of element("tree").querySelectorAll(".marks")) {
    people.renderMarks(marks, marks.dataset.item);
  }
}

// Opens the file that a person has open, and goes to their cursor.
async function goTo(person) {
  const item = items.find((one) => one.id === person.item);
  if (!item) {
    return;
  }

  reveal(item);
  await choose(item);
  if (editor.fileId() === item.id) {
    editor.follow(person.connection);
  }
}

// Opens the folders around a file.
function reveal(item) {
  for (const folder of items) {
    if (folder.kind === "folder" && item.path.startsWith(`${folder.path}/`)) {
      closed.delete(folder.id);
    }
  }
}

// Opens the file of a problem of the build, at its line.
async function openProblem({ file, line }) {
  const item = items.find((one) => one.path === file && one.kind !== "folder");
  if (!item) {
    return;
  }

  reveal(item);
  await choose(item);
  if (line && editor.fileId() === item.id) {
    editor.goToLine(item.id, line);
  }
}

export async function openProject(id) {
  // The connection of the other project must stay until its text is saved.
  if (liveProject !== null && liveProject !== id && editor.isUnsaved()) {
    held = true;
    location.replace(`#/p/${liveProject}`);
    return;
  }

  if (liveProject !== id) {
    disconnect();
    connect(id);
  }

  if (held) {
    held = false;
    element("notice").textContent = "Wait until your text is saved.";
  }

  if (id !== projectId) {
    projectId = id;
    project = null;
    items = [];
    selected = editor.fileId();
    shown = "";
    closed.clear();
    element("project-name").textContent = "";
    element("tree").replaceChildren();
    element("download-zip").href = `api/projects/${encodeURIComponent(id)}/zip`;
    await showFile();
  }

  await loadTree();
}

export function closeProject() {
  projectId = null;
  asked++;
  editor.saved().then(() => {
    // Text that cannot be saved stays in the tab; it is only given up after the question of show().
    if (projectId === null && !editor.isUnsaved()) {
      disconnect();
    }
  });
}

// Loads the tree again. A project that is gone leads back to the list.
export async function loadTree() {
  if (projectId === null) {
    return;
  }

  const number = ++asked;
  let answer;
  try {
    answer = await get(`api/projects/${encodeURIComponent(projectId)}/items`);
  } catch (error) {
    if (number === asked) {
      loadFailed(error.message);
      if (error.code === "not_found" && !editor.isUnsaved()) {
        loadError.goingBack = true;
        location.replace("#/");
      }
    }

    return;
  }

  if (number === asked) {
    loadWorked();
    await applyTree(answer);
  }
}

// A tree of the server, newer than any answer that is still on its way.
async function takeTree({ project: changed, items: list }) {
  if (changed.id === projectId) {
    asked++;
    await applyTree({ project: changed, items: list });
  }
}

async function applyTree(answer) {
  project = answer.project;
  items = answer.items;
  element("project-name").textContent = project.name;
  const now = JSON.stringify(answer);
  if (now !== shown) {
    shown = now;
    render();
  }

  await showFile();
}

function render() {
  const tree = element("tree");
  const focused = tree.contains(document.activeElement) ? document.activeElement.dataset.key : undefined;
  tree.replaceChildren(...buildTree(items).map(row));
  if (focused) {
    tree.querySelector(`[data-key="${CSS.escape(focused)}"]`)?.focus();
  }
}

function row({ item, name, children }) {
  const folder = item.kind === "folder";
  const open = folder && !closed.has(item.id);
  const icon = folder ? (open ? "▾ " : "▸ ") : "";
  const main = item.id === project.mainFileId ? " (main file)" : "";
  const label = button(icon + name + main, () => (folder ? toggle(item) : choose(item)));
  label.className = "name";
  label.dataset.key = item.id;
  if (folder) {
    label.setAttribute("aria-expanded", String(open));
  } else {
    label.setAttribute("aria-current", String(item.id === selected));
  }

  const marks = create("span", { className: "marks" });
  marks.dataset.item = item.id;
  people.renderMarks(marks, item.id);
  const line = create("div", { className: "row" }, label, marks, menu(item, name));
  if (folder) {
    takeDrops(line, item);
  }

  const node = create("li", {}, line);
  if (open) {
    node.append(create("ul", {}, ...children.map(row)));
  }

  return node;
}

// Files that are dropped on the row of a folder are uploaded into it.
function takeDrops(line, folder) {
  line.addEventListener("dragover", (event) => {
    if (event.dataTransfer.types.includes("Files")) {
      event.preventDefault();
      line.classList.add("drop");
    }
  });
  line.addEventListener("dragleave", (event) => {
    if (!line.contains(event.relatedTarget)) {
      line.classList.remove("drop");
    }
  });
  line.addEventListener("drop", (event) => {
    event.preventDefault();
    line.classList.remove("drop");
    startUpload(projectId, folder.path, [...event.dataTransfer.files], loadTree);
  });
}

// Asks for files and uploads them into a folder, "" for the top of the project.
function chooseFiles(folder) {
  const input = element("upload-input");
  const id = projectId;
  input.value = ""; // so that the same files can be chosen again
  input.onchange = () => startUpload(id, folder, [...input.files], loadTree);
  input.click();
}

function toggle(item) {
  if (!closed.delete(item.id)) {
    closed.add(item.id);
  }

  render();
}

async function choose(item) {
  selected = item.id;
  render();
  document.querySelector('.panes button[data-pane="editor"]').click();
  await showFile();
}

// Text files are shown in the editor, images as a preview.
async function showFile() {
  const item = items.find((one) => one.id === selected);
  // A file that is gone stays in the editor: the server says "closed", and the text is kept.
  if (!item && selected !== null && editor.fileId() === selected) {
    return;
  }

  const wanted = selected;
  const shownNow = await editor.show(item?.kind === "text" ? item : null);
  if (shownNow === null || wanted !== selected) {
    return;
  }

  if (!shownNow) {
    // The editor keeps its file, so the tree marks that one again.
    selected = editor.fileId();
    render();
    return;
  }

  const title = element("file-title");
  const preview = element("preview");
  const image = item?.kind === "binary" && /\.(png|jpe?g|gif|webp)$/i.test(item.path);
  preview.hidden = !image;
  if (image) {
    const source = `api/items/${item.id}/content`;
    preview.alt = item.path;
    if (preview.getAttribute("src") !== source) {
      preview.src = source;
    }
  } else {
    preview.removeAttribute("src");
  }

  if (item?.kind === "text" || image) {
    title.textContent = item.path;
  } else {
    title.textContent = item ? `${item.path} cannot be shown.` : "Choose a file in the column Files.";
  }
}

function menu(item, name) {
  const summary = create("summary", { textContent: "⋯" });
  summary.setAttribute("aria-label", `Menu for ${name}`);
  summary.dataset.key = `menu-${item.id}`;
  const details = create("details");
  const entry = (text, onClick) => button(text, () => {
    details.open = false;
    element("notice").textContent = "";
    onClick();
  });
  const main = entry("Set as main file", () => setMain(item));
  main.disabled = !(item.kind === "text" && !item.path.includes("/") && item.path.toLowerCase().endsWith(".tex"));
  const transfer = item.kind === "folder"
    ? entry("Upload", () => chooseFiles(item.path))
    : create("a", { href: `api/items/${item.id}/content?download=1`, download: "", textContent: "Download" });
  details.append(summary, create("div", { className: "menu-items" },
    transfer,
    entry("Rename", () => rename(item, name)),
    entry("Move", () => move(item)),
    entry("Delete", () => remove(item)),
    main));
  details.addEventListener("keydown", (event) => {
    if (event.key === "Escape") {
      details.open = false;
      summary.focus();
    }
  });
  details.addEventListener("toggle", () => {
    if (details.open) {
      for (const other of element("tree").querySelectorAll("details[open]")) {
        other.open = other === details;
      }
    }
  });
  return details;
}

function rename(item, name) {
  const folder = item.path.slice(0, item.path.length - name.length);
  ask({
    title: `Rename ${name}`,
    label: "New name",
    value: name,
    action: "Rename",
    run: (value) => {
      if (value.includes("/")) {
        throw new Error("A name cannot contain /. Use Move to change the folder.");
      }

      return post(`api/items/${item.id}/move`, { path: folder + value });
    },
    after: loadTree,
  });
}

function move(item) {
  ask({
    title: `Move ${item.path}`,
    label: "New path, for example chapters/one.tex",
    value: item.path,
    action: "Move",
    run: (path) => post(`api/items/${item.id}/move`, { path }),
    after: loadTree,
  });
}

function remove(item) {
  const what = item.kind === "folder" ? `${item.path} and everything in it` : item.path;
  ask({
    title: "Delete",
    text: `Delete ${what}? It can be restored for 30 days.`,
    action: "Delete",
    run: () => post(`api/items/${item.id}/delete`),
    after: loadTree,
  });
}

async function setMain(item) {
  try {
    await post(`api/projects/${item.projectId}/main`, { itemId: item.id });
  } catch (error) {
    element("notice").textContent = error.message;
  }

  await loadTree();
}

function createItem(kind, title) {
  const id = encodeURIComponent(projectId);
  ask({
    title,
    label: "Name or path, for example chapters/one.tex",
    action: "Create",
    run: (path) => post(`api/projects/${id}/items`, { path, kind }),
    after: loadTree,
  });
}

export function initTree() {
  editor.initEditor();
  guardFileDrops(window);
  build.initBuild({
    saved: editor.saved,
    post,
    name: currentName,
    open: openProblem,
    mark: editor.showProblems,
  });
  element("new-file").addEventListener("click", () => createItem("text", "New file"));
  element("new-folder").addEventListener("click", () => createItem("folder", "New folder"));
  element("upload").addEventListener("click", () => chooseFiles(""));
  element("deleted-files").addEventListener("click", () => {
    const id = encodeURIComponent(projectId);
    showDeleted(
      "Deleted files",
      async () => (await get(`api/projects/${id}/deleted`)).map((one) => ({ ...one, label: one.path })),
      (item) => post(`api/items/${item}/restore`),
      loadTree,
    );
  });
  document.addEventListener("click", (event) => {
    for (const details of element("tree").querySelectorAll("details[open]")) {
      if (!details.contains(event.target)) {
        details.open = false;
      }
    }
  });
}
