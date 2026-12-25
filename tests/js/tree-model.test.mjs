import assert from "node:assert/strict";
import { test } from "node:test";

const load = () => import("../../src/Ltx/wwwroot/js/tree-model.js");
const item = (path, kind = "text") => ({ id: path, projectId: "p", path, kind, size: 0 });
const names = (nodes) => nodes.map((node) => node.name);

test("no items give no nodes", async () => {
  const { buildTree } = await load();

  assert.deepEqual(buildTree([]), []);
});

test("a file is a node with its item, its name and no children", async () => {
  const { buildTree } = await load();
  const file = item("main.tex");

  assert.deepEqual(buildTree([file]), [{ item: file, name: "main.tex", children: [] }]);
});

test("items are nested in their folders, named by the last part of the path", async () => {
  const { buildTree } = await load();
  const items = [item("a/b/c.tex"), item("a", "folder"), item("a/b", "folder")];

  const [a, ...rest] = buildTree(items);

  assert.deepEqual(rest, []);
  assert.equal(a.name, "a");
  assert.deepEqual(names(a.children), ["b"]);
  assert.deepEqual(names(a.children[0].children), ["c.tex"]);
  assert.equal(a.children[0].children[0].item.path, "a/b/c.tex");
});

test("folders come first, then names in the order of localeCompare, at every level", async () => {
  const { buildTree } = await load();
  const items = [
    item("b.tex"),
    item("A.tex"),
    item("ç.tex"),
    item("z", "folder"),
    item("m", "folder"),
    item("m/y.tex"),
    item("m/x.tex"),
    item("m/w", "folder"),
  ];

  const tree = buildTree(items);

  assert.deepEqual(names(tree), ["m", "z", "A.tex", "b.tex", "ç.tex"]);
  assert.deepEqual(names(tree[0].children), ["w", "x.tex", "y.tex"]);
});

test("a folder is not confused with a file that starts with its name", async () => {
  const { buildTree } = await load();

  const tree = buildTree([item("a", "folder"), item("ab.tex"), item("a/c.tex")]);

  assert.deepEqual(names(tree), ["a", "ab.tex"]);
  assert.deepEqual(names(tree[0].children), ["c.tex"]);
});
