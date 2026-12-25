// The menus of the file column: what they offer, and where a new or moved item goes.
import assert from "node:assert/strict";
import { test } from "node:test";
import { fakePage, response, settle } from "./fake-page.mjs";

const element = fakePage();
const item = (id, path, kind) => ({ id, projectId: "p1", path, kind, size: 0 });
const tree = {
  project: { id: "p1", name: "Thesis", mainFileId: "f1" },
  items: [
    item("d1", "chapters", "folder"), item("d2", "chapters/old", "folder"), item("d3", "images", "folder"),
    item("f1", "main.tex", "text"), item("f2", "other.tex", "text"),
  ],
};
const posts = [];
globalThis.fetch = async (url, options) => {
  if (options?.method === "POST") {
    posts.push([url, JSON.parse(options.body)]);
    return response(200, { id: "new" });
  }

  return response(200, url === "api/projects/p1/items" ? tree : []);
};
globalThis.localStorage = { getItem: () => null, setItem() {} };
globalThis.WebSocket = class {
  send() {}
  close() {}
};

// The entries of the menu in the line number "index".
const entries = (index) => [...element("tree").children[index].children[0].children[2].children[1].children];
const names = (index) => entries(index).map((one) => one.textContent);
const press = (index, name) => entries(index).find((one) => one.textContent === name).click();
const submit = async () => {
  await element("ask-form").onsubmit({ preventDefault() {} });
  await settle();
};

test("the menus of the file column", async (t) => {
  t.mock.timers.enable({ apis: ["setTimeout"] });
  const projects = await import("../../src/Ltx/wwwroot/js/projects.js");
  projects.initProjects();
  location.hash = "#/p/p1";
  window.fire("hashchange");
  await settle();

  assert.deepEqual(names(0), ["New file", "New folder", "Upload", "Rename", "Move", "Delete"]);
  assert.deepEqual(names(2), ["Download", "Rename", "Move", "Delete"], "the main file cannot be chosen again");
  assert.deepEqual(names(3), ["Download", "Set as main file", "Rename", "Move", "Delete"]);

  press(0, "New file");
  assert.equal(element("ask-select").hidden, true);
  element("ask-input").value = "one.tex";
  await submit();
  assert.deepEqual(posts.pop(), ["api/projects/p1/items", { path: "chapters/one.tex", kind: "text" }]);

  press(0, "Move");
  assert.equal(element("ask-input").hidden, true);
  assert.deepEqual([...element("ask-select").children].map((one) => one.value), ["", "images"],
    "a folder cannot go into itself");
  element("ask-select").value = "images";
  await submit();
  assert.deepEqual(posts.pop(), ["api/items/d1/move", { path: "images/chapters" }]);
});
