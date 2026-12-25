// The wish to follow a person whose cursor is not known yet.
import assert from "node:assert/strict";
import { test } from "node:test";
import { fakePage, views } from "./fake-page.mjs";

const element = fakePage();
let editor;

const person = (connection, item = "f1") => ({ connection, name: connection, color: 1, item });

// The file f1 is open and shown, with two others in it.
async function open(t) {
  t.mock.timers.enable({ apis: ["setTimeout"] });
  if (!editor) {
    editor = await import("../../src/Ltx/wwwroot/js/editor.js");
    editor.initEditor();
  }

  editor.reset();
  editor.attach(() => {});
  editor.setOnline(true);
  await editor.show({ id: "f1", path: "a.tex" });
  editor.receive({ type: "doc", item: "f1", version: 0, text: "one\ntwo\nthree" });
  editor.showPeople([person("ali"), person("eda")]);
  const view = views.at(-1);
  view.scrolls.length = 0;
  return view;
}

const cursor = (connection, head) => editor.receive(
  { type: "cursor", connection, item: "f1", version: 0, anchor: head, head });

test("a followed cursor that arrives within 5 seconds is scrolled to, once", async (t) => {
  const view = await open(t);

  editor.follow("ali");
  t.mock.timers.tick(4999);
  cursor("ali", 5);
  cursor("ali", 6);

  assert.deepEqual(view.scrolls, [5]);
});

test("the wish to follow ends after 5 seconds", async (t) => {
  const view = await open(t);

  editor.follow("ali");
  t.mock.timers.tick(5000);
  cursor("ali", 5);

  assert.deepEqual(view.scrolls, [], "a cursor after 5 seconds must not scroll");
});

for (const type of ["wheel", "touchstart", "pointerdown"]) {
  test(`the wish to follow ends when the user scrolls (${type} on #code)`, async (t) => {
    const view = await open(t);

    editor.follow("ali");
    element("code").fire(type);
    cursor("ali", 5);

    assert.deepEqual(view.scrolls, [], `after ${type} on #code the cursor must not scroll`);
  });
}

test("the wish to follow ends when that person leaves the file", async (t) => {
  const view = await open(t);

  editor.follow("ali");
  editor.showPeople([person("ali", "f2"), person("eda")]);
  editor.showPeople([person("ali"), person("eda")]);
  cursor("ali", 5);

  assert.deepEqual(view.scrolls, [], "a person who left and came back must not scroll the view");
});

test("the wish to follow stays when another person leaves the file", async (t) => {
  const view = await open(t);

  editor.follow("ali");
  editor.showPeople([person("ali"), person("eda", "f2")]);
  cursor("ali", 5);

  assert.deepEqual(view.scrolls, [5]);
});

test("a click on a second person replaces the first wish, with 5 seconds of its own", async (t) => {
  const view = await open(t);

  editor.follow("ali");
  t.mock.timers.tick(4000);
  editor.follow("eda");
  t.mock.timers.tick(2000);
  cursor("ali", 2);
  cursor("eda", 7);

  assert.deepEqual(view.scrolls, [7], "only the second person is followed, also after the time of the first");
});
