// The tree and the question whether the unsaved text of a refused file may be lost.
import assert from "node:assert/strict";
import { test } from "node:test";
import { fakePage, response, settle, views } from "./fake-page.mjs";

const element = fakePage();
const file = (id, path) => ({ id, projectId: "p1", path, kind: "text", size: 0 });
const tree = {
  project: { id: "p1", name: "Thesis", mainFileId: null },
  items: [file("f1", "a.tex"), file("f2", "b.tex")],
};
globalThis.fetch = async (url) => response(200, url === "api/projects/p1/items" ? tree : []);
globalThis.localStorage = { getItem: () => null, setItem() {} };
let socket;
globalThis.WebSocket = class {
  constructor() {
    socket = this;
  }

  send() {}
  close() {}
};
const questions = [];
let yes = false;
window.confirm = (question) => {
  questions.push(question);
  return yes;
};

const receive = async (message) => {
  socket.onmessage({ data: JSON.stringify(message) });
  await settle();
};
// The button with the name of the file, in the row number "index" of the tree.
const row = (index) => element("tree").children[index].children[0].children[0];
const current = () => [0, 1].map((index) => row(index)["aria-current"]);
const click = async (index) => {
  row(index).click();
  await settle();
};

test("after no the tree and the editor stay as they were, and only a new click asks again", async (t) => {
  t.mock.timers.enable({ apis: ["setTimeout"] });
  const projects = await import("../../src/Ltx/wwwroot/js/projects.js");
  const editor = await import("../../src/Ltx/wwwroot/js/editor.js");
  projects.initProjects();
  location.hash = "#/p/p1";
  window.fire("hashchange");
  await settle();
  socket.onopen();
  await receive({ type: "welcome", connection: "c", name: "Ali" });
  await click(0);
  await receive({ type: "doc", item: "f1", version: 0, text: "one" });
  views.at(-1).dispatch({ changes: { from: 0, insert: "x" }, userEvent: "input" });
  await receive({ type: "rejected", item: "f1" });

  await click(1);

  assert.equal(questions.length, 1, "clicking another file must ask");
  assert.equal(editor.fileId(), "f1");
  assert.deepEqual(current(), ["true", "false"], "the tree must still mark the old file after no");

  await receive({ type: "tree", ...tree, project: { ...tree.project, name: "Thesis 2" } });
  assert.equal(questions.length, 1, "a new tree must not ask again");

  yes = true;
  await click(1);

  assert.equal(questions.length, 2);
  assert.equal(editor.fileId(), "f2");
  assert.deepEqual(current(), ["false", "true"]);
});
