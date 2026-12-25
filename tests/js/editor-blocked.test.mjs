// A refused or deleted file with unsaved text must not lock the page.
import assert from "node:assert/strict";
import { test } from "node:test";
import { fakePage, settle, views } from "./fake-page.mjs";

fakePage();
const lost = "The text of this file that is not saved will be lost. Go on?";
const other = { id: "f2", path: "b.tex" };
const questions = [];
let yes = true;
window.confirm = (question) => {
  questions.push(question);
  return yes;
};
let editor;

// The file f1 is open, with typed text that is not saved yet.
async function typed(t) {
  t.mock.timers.enable({ apis: ["setTimeout"] });
  if (!editor) {
    editor = await import("../../src/Ltx/wwwroot/js/editor.js");
    editor.initEditor();
  }

  editor.reset();
  editor.attach(() => {});
  editor.setOnline(true);
  await editor.show({ id: "f1", path: "a.tex" });
  editor.receive({ type: "doc", item: "f1", version: 0, text: "one" });
  views.at(-1).dispatch({ changes: { from: 0, insert: "x" }, userEvent: "input" });
  questions.length = 0;
  yes = true;
}

const refuse = (type) => editor.receive({ type, item: "f1" });

// What a promise has given by now; undefined while it waits.
async function soon(promise) {
  let value;
  promise.then((result) => {
    value = result ?? "done";
  });
  await settle();
  return value;
}

for (const [type, name] of [["rejected", "refused"], ["closed", "deleted"]]) {
  test(`another file opens after yes when the ${name} one has unsaved text`, async (t) => {
    await typed(t);
    refuse(type);

    const shown = await soon(editor.show(other));

    assert.equal(shown, true, "show must not wait for a save that cannot happen");
    assert.deepEqual(questions, [lost]);
    assert.equal(editor.fileId(), "f2");
  });

  test(`after no the ${name} file stays with its text`, async (t) => {
    await typed(t);
    refuse(type);
    yes = false;

    const shown = await soon(editor.show(other));

    assert.equal(shown, false, "show must give false after no");
    assert.deepEqual(questions, [lost]);
    assert.equal(editor.fileId(), "f1");
    assert.equal(editor.isUnsaved(), true);
    assert.equal(views.at(-1).state.doc.toString(), "xone");
  });
}

test("showing no file, as for an image, asks too", async (t) => {
  await typed(t);
  refuse("rejected");

  const shown = await soon(editor.show(null));

  assert.equal(shown, true, "show must not wait for a save that cannot happen");
  assert.deepEqual(questions, [lost]);
  assert.equal(editor.fileId(), null);
});

test("a file that is refused while another one waits for its save asks then", async (t) => {
  await typed(t);
  let shown;
  editor.show(other).then((value) => {
    shown = value;
  });
  await settle();
  assert.equal(shown, undefined, "a text that can still be saved is waited for");
  assert.deepEqual(questions, []);

  refuse("rejected");
  await settle();

  assert.deepEqual(questions, [lost], "the question must come when the file is refused");
  assert.equal(shown, true);
  assert.equal(editor.fileId(), "f2");
});

test("Build does not wait for a refused file", async (t) => {
  await typed(t);
  refuse("rejected");

  assert.equal(await soon(editor.saved()), "done", "saved() must resolve for a file that cannot be saved");
});

test("a Build that already waits goes on when the file is deleted", async (t) => {
  await typed(t);
  let done = false;
  editor.saved().then(() => {
    done = true;
  });
  await settle();
  assert.equal(done, false);

  refuse("closed");
  await settle();

  assert.equal(done, true, "saved() must resolve when the file cannot be saved any more");
});
